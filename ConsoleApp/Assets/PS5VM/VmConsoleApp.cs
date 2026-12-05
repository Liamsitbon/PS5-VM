using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Ps5Vm
{
    public sealed class VmConsoleApp : MonoBehaviour
    {
        private sealed class Guest
        {
            internal readonly string Label;
            internal readonly string ImagePath;
            internal readonly string Location;
            internal bool IsEfi => ExtensionIs(ImagePath, ".efi");
            internal bool IsIso => ExtensionIs(ImagePath, ".iso");
            internal bool IsPc => IsIso || ExtensionIs(ImagePath, ".img");
            internal Guest(string label, string imagePath, string location)
            {
                Label = label;
                ImagePath = imagePath;
                Location = location;
            }
        }

        private static readonly string[] LinuxCommands = {
            "uname -a", "ls -la", "free", "pwd", "reboot -f", "poweroff -f"
        };
        private static readonly string[] DemoCommands = { "hello", "q" };
        private static readonly string[] EfiCommands = Array.Empty<string>();
        private static readonly Color Background = new Color32(12, 19, 29, 255);
        private static readonly Color Panel = new Color32(24, 35, 49, 255);
        private static readonly Color Terminal = new Color32(8, 15, 23, 255);
        private static readonly Color Highlight = new Color32(87, 226, 194, 255);
        private static readonly Color Text = new Color32(239, 246, 255, 255);
        private static readonly Color Muted = new Color32(169, 190, 208, 255);

        private readonly List<Guest> guests = new List<Guest>();
        private readonly TerminalOutput terminal = new TerminalOutput();
        private Rv32Machine vm;
        private NativePcGuest pc;
        private int pointerButtons;
        private KeyCode controllerKey;
        private Guest active;
        private long lastClock;
        private int guestIndex, commandIndex, topGuest;
        private int terminalRevision = -1;
        private bool paused, commandFocus, captureKeyboard;
        private bool navigationHeld, lastVertical;
        private string notice = "";
        private string command = "";
        private string terminalText = "";
        private GUIStyle titleStyle, labelStyle, mutedStyle, monoStyle, buttonStyle, selectedStyle;
        private GUIStyle fieldStyle;
        private Font terminalFont;
        private RemoteSerial remote;
        private int sharedRevision = -1;
        private float nextPreview;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Open()
        {
            if (FindObjectOfType<VmConsoleApp>() == null)
                new GameObject("PS5 VM").AddComponent<VmConsoleApp>();
        }

        private string MediaDirectory => Path.Combine(Application.streamingAssetsPath, "PS5VM");
        private string[] Commands => active?.IsEfi == true || active?.IsPc == true ? EfiCommands :
            active?.ImagePath == null ? DemoCommands : LinuxCommands;

        private void Awake()
        {
            Application.targetFrameRate = 60;
            terminalFont = Resources.Load<Font>("IBMPlexMono-Regular");
            RefreshGuests();
        }

        private void RefreshGuests()
        {
            guests.Clear();
            guests.Add(new Guest("Guest self-test", null, "Built in"));
            try
            {
                AddGuests(MediaDirectory, "App content");
                AddGuests(Path.Combine(Application.persistentDataPath, "GuestMedia"), "App storage");
                string rootSetting = Path.Combine(MediaDirectory, "media-root.txt");
                if (File.Exists(rootSetting))
                {
                    var root = new FileInfo(rootSetting);
                    if (root.Length > 2048)
                        throw new IOException("The guest media setting is larger than 2 KiB.");
                    string path = File.ReadAllText(root.FullName).Trim();
                    if (!Path.IsPathRooted(path))
                        throw new IOException("The configured guest media folder must be absolute.");
                    AddGuests(path, "Approved media");
                }
                notice = "";
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is NotSupportedException)
            {
                notice = error.Message;
            }
            guestIndex = Mathf.Clamp(guestIndex, 0, guests.Count - 1);
            topGuest = 0;
            EnsureSelectionVisible();
        }

        private static bool ExtensionIs(string path, string extension)
        {
            return string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
        }

        private void AddGuests(string folder, string location)
        {
            if (!Directory.Exists(folder)) return;
            foreach (string path in Directory.EnumerateFiles(folder).Where(path =>
                ExtensionIs(path, ".bin") || ExtensionIs(path, ".efi") ||
                ExtensionIs(path, ".img") || ExtensionIs(path, ".iso"))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Take(32))
            {
                guests.Add(new Guest(Path.GetFileName(path), path, location));
            }
        }

        private static byte[] ReadLimited(string path, int limit)
        {
            using (var stream = File.OpenRead(path))
            {
                long length = stream.Length;
                if (length <= 0 || length > limit)
                    throw new IOException($"Invalid guest file size for {Path.GetFileName(path)}.");
                var buffer = new byte[(int)length];
                int read = 0;
                while (read < buffer.Length)
                {
                    int count = stream.Read(buffer, read, buffer.Length - read);
                    if (count == 0)
                        throw new EndOfStreamException("Guest media ended prematurely.");
                    read += count;
                }
                return buffer;
            }
        }

        private void Boot(Guest guest)
        {
            try
            {
                Rv32Machine nextMachine = guest.IsPc ? null : guest.IsEfi
                    ? Rv32Machine.StartEfi(ReadLimited(guest.ImagePath, 16 * 1024 * 1024), terminal.Write)
                    : LoadLinux(guest);
                ClosePc();
                if (guest.IsPc)
                {
                    string firmware = Path.Combine(MediaDirectory, "PCFirmware");
                    pc = new NativePcGuest(firmware, guest.ImagePath, guest.IsIso);
                }
                terminal.Clear();
                remote?.ClearInput();
                if (remote != null && (guest.IsPc || guest.IsEfi))
                    remote.InputAllowed = false;
                active = guest;
                vm = nextMachine;
                paused = false;
                commandIndex = 0;
                commandFocus = false;
                command = "";
                notice = "";
                lastClock = Stopwatch.GetTimestamp();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is NotSupportedException)
            {
                notice = error.Message;
            }
        }

        private Rv32Machine LoadLinux(Guest guest)
        {
            string dtb = guest.ImagePath == null ? null : Path.ChangeExtension(guest.ImagePath, ".dtb");
            if (dtb == null || !File.Exists(dtb))
                dtb = Path.Combine(MediaDirectory, "default.dtb");

            byte[] tree = ReadLimited(dtb, 65536);
            byte[] image = guest.ImagePath == null ? DemoGuest.Image() :
                ReadLimited(guest.ImagePath, Rv32Machine.MemoryBytes - tree.Length - 200);
            return new Rv32Machine(image, tree, terminal.Write);
        }

        private void SendCommand(string input)
        {
            if (vm == null || !vm.Running || active?.IsEfi == true) return;
            string text = input ?? "";
            foreach (byte value in Encoding.ASCII.GetBytes(text))
                if (!vm.SendInput(value)) return;
            vm.SendInput(13);
            command = "";
        }

        private void PauseOrResume()
        {
            if ((vm == null || !vm.Running) && (pc == null || pc.StopReason != null)) return;
            paused = !paused;
            lastClock = Stopwatch.GetTimestamp();
        }

        private void End()
        {
            vm = null;
            ClosePc();
            active = null;
            remote?.ClearInput();
            paused = false;
            notice = "VM stopped";
        }

        private void Update()
        {
            ReadController();
            UpdateRemote();
            if (paused) return;

            if (pc != null && pc.StopReason == null)
            {
                long budget = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 140;
                for (int i = 0; i < 64 && pc.StopReason == null && Stopwatch.GetTimestamp() < budget; i++)
                    pc.Step();
                pc.Refresh();
                return;
            }
            if (vm == null || !vm.Running) return;

            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 18; i++)
            {
                long now = Stopwatch.GetTimestamp();
                uint elapsed = (uint)Math.Min(100000.0, (now - lastClock) * (1000000.0 / Stopwatch.Frequency));
                lastClock = now;
                if (vm.RunSlice(24576, elapsed) == 0 ||
                    Stopwatch.GetTimestamp() - start > Stopwatch.Frequency / 140)
                    break;
            }
        }

        private void ToggleRemote()
        {
            if (remote != null)
            {
                StopRemote();
                notice = "Remote console disconnected";
                return;
            }

            string folder = Path.Combine(Application.persistentDataPath, "RemoteIdentity");
            try
            {
                byte[] password = ReadLimited(Path.Combine(folder, "remote-password.txt"), 1024);
                remote = new RemoteSerial(System.Net.IPAddress.Any, 48290, Path.Combine(folder, "remote.pfx"),
                    Encoding.ASCII.GetString(password).Trim());
                sharedRevision = -1;
                nextPreview = 0;
                notice = "Remote console listening in view-only mode";
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is System.Net.Sockets.SocketException || error is System.Security.Cryptography.CryptographicException ||
                error is System.Security.Authentication.AuthenticationException || error is NotSupportedException)
            {
                notice = $"Remote console: {error.Message}";
            }
        }

        private void UpdateRemote()
        {
            if (remote == null) return;
            if (vm != null && vm.Running && active?.IsEfi != true)
            {
                if (!paused)
                    for (int i = 0; i < 256 && remote.TryDequeue(out byte value); i++)
                        if (!vm.SendInput(value)) break;
            }
            else
                remote.ClearInput();

            float now = Time.realtimeSinceStartup;
            if (now >= nextPreview && sharedRevision != terminal.Revision)
            {
                remote.Publish(pc == null ? terminal.Tail(45) : "The PC guest is using the local VGA display.");
                sharedRevision = terminal.Revision;
                nextPreview = now + 0.25f;
            }
        }

        private void StopRemote()
        {
            remote?.Dispose();
            remote = null;
        }

        private void ClosePc()
        {
            pc?.Dispose();
            pc = null;
            controllerKey = KeyCode.None;
            pointerButtons = 0;
        }

        private void OnDisable()
        {
            StopRemote();
            ClosePc();
        }

        private void EnsureSelectionVisible()
        {
            if (guestIndex < topGuest) topGuest = guestIndex;
            if (guestIndex >= topGuest + 6) topGuest = guestIndex - 5;
        }

        private void ReadController()
        {
            if (pc != null)
            {
                if (Input.GetKeyDown(KeyCode.JoystickButton2)) PauseOrResume();
                if (Input.GetKeyDown(KeyCode.JoystickButton1)) End();
                if (pc == null || paused) return;
                float horizontal = Input.GetAxisRaw("Horizontal");
                float vertical = Input.GetAxisRaw("Vertical");
                KeyCode direction = KeyCode.None;
                if (Mathf.Abs(horizontal) > 0.6f)
                    direction = horizontal > 0 ? KeyCode.RightArrow : KeyCode.LeftArrow;
                else if (Mathf.Abs(vertical) > 0.6f)
                    direction = vertical > 0 ? KeyCode.UpArrow : KeyCode.DownArrow;

                if (direction != controllerKey)
                {
                    pc.Key(controllerKey, false);
                    controllerKey = direction;
                    pc.Key(controllerKey, true);
                }
                if (Input.GetKeyDown(KeyCode.JoystickButton0)) pc.Key(KeyCode.Return, true);
                if (Input.GetKeyUp(KeyCode.JoystickButton0)) pc.Key(KeyCode.Return, false);
                return;
            }

            bool up = Input.GetKey(KeyCode.W) && !captureKeyboard;
            bool down = Input.GetKey(KeyCode.S) && !captureKeyboard;
            if (!captureKeyboard)
            {
                float vertical = Input.GetAxisRaw("Vertical");
                up |= vertical > 0.6f;
                down |= vertical < -0.6f;
            }
            if (up || down)
            {
                if (!navigationHeld || lastVertical != up)
                {
                    int direction = up ? -1 : 1;
                    if (commandFocus && Commands.Length != 0)
                        commandIndex = Mathf.Clamp(commandIndex + direction, 0, Commands.Length - 1);
                    else
                    {
                        guestIndex = Mathf.Clamp(guestIndex + direction, 0, guests.Count - 1);
                        EnsureSelectionVisible();
                    }
                }
                lastVertical = up;
            }
            navigationHeld = up || down;
            if (Input.GetKeyDown(KeyCode.JoystickButton0))
            {
                if (commandFocus && Commands.Length != 0) SendCommand(Commands[commandIndex]);
                else Boot(guests[guestIndex]);
            }
            if (Input.GetKeyDown(KeyCode.JoystickButton1) && Commands.Length != 0) commandFocus = !commandFocus;
            if (Input.GetKeyDown(KeyCode.JoystickButton2)) PauseOrResume();
            if (Input.GetKeyDown(KeyCode.JoystickButton3) && vm != null && vm.Running)
                vm.SendInput(3);
        }

        private static GUIStyle LabelStyle(int size, Color color, bool strong = false)
        {
            return new GUIStyle(GUI.skin.label) {
                fontSize = size, fontStyle = strong ? FontStyle.Bold : FontStyle.Normal,
                normal = { textColor = color }, clipping = TextClipping.Clip
            };
        }

        private void Styles()
        {
            if (titleStyle != null) return;
            titleStyle = LabelStyle(35, Text, true);
            labelStyle = LabelStyle(20, Text, true);
            mutedStyle = LabelStyle(16, Muted);
            monoStyle = LabelStyle(15, Text);
            if (terminalFont != null) monoStyle.font = terminalFont;
            buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 16, alignment = TextAnchor.MiddleCenter };
            selectedStyle = new GUIStyle(buttonStyle) { fontStyle = FontStyle.Bold };
            fieldStyle = new GUIStyle(GUI.skin.textField) { fontSize = 17, alignment = TextAnchor.MiddleLeft };
        }

        private static void Fill(Rect rect, Color color)
        {
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }

        private bool Button(Rect rect, string text, bool highlighted = false)
        {
            Color previous = GUI.backgroundColor;
            GUI.backgroundColor = highlighted ? Highlight : Panel;
            bool clicked = GUI.Button(rect, text, highlighted ? selectedStyle : buttonStyle);
            GUI.backgroundColor = previous;
            return clicked;
        }

        private void OnGUI()
        {
            Styles();
            Fill(new Rect(0, 0, Screen.width, Screen.height), Background);
            float zoom = Mathf.Min(Screen.width / 1280f, Screen.height / 720f);
            Matrix4x4 previous = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(
                new Vector3((Screen.width - 1280 * zoom) / 2f, (Screen.height - 720 * zoom) / 2f),
                Quaternion.identity, new Vector3(zoom, zoom, 1));

            GUI.Label(new Rect(52, 35, 440, 52), "PS5 VM", titleStyle);
            string subtitle = remote == null ? (pc == null ? "RISC-V guest console" : "Legacy x86 PC guest") :
                $"TLS port {remote.Port}   ·   Pairing code {remote.PairingCode}";
            GUI.Label(new Rect(54, 88, 770, 26), subtitle, mutedStyle);
            if (Button(new Rect(467, 48, 161, 32), remote == null ? "Start remote" : "Stop remote"))
                ToggleRemote();
            if (remote != null && pc == null && active?.IsEfi != true && Button(new Rect(637, 48, 179, 32),
                remote.InputAllowed ? "Disable remote input" : "Allow remote input"))
                remote.InputAllowed = !remote.InputAllowed;
            string status = pc != null ? pc.StopReason ?? (paused ? "Paused" : "Running") :
                vm == null ? "Ready" : !vm.Running ? vm.StopReason : paused ? "Paused" : "Running";
            GUI.Label(new Rect(840, 55, 380, 34), status, labelStyle);
            GUI.Label(new Rect(840, 89, 380, 23),
                pc != null ? "i386 / i586    •    128 MiB RAM" :
                vm == null ? "RV32IMA    •    64 MiB RAM" :
                $"PC 0x{vm.ProgramCounter:X8}    •    {vm.Cycles:N0} guest cycles", mutedStyle);

            DrawGuests();
            if (pc != null) DrawPc();
            else DrawTerminal();
            string controls = pc != null ?
                "Click the VGA display for mouse input   |   Controller: stick sends arrow keys, confirm sends Enter" :
                "Controller   Stick: select   |   Confirm: boot / send   |   Back: switch panel   |   Square: pause   |   Triangle: Ctrl+C";
            GUI.Label(new Rect(52, 661, 1180, 30), notice.Length > 0 ? notice : controls, mutedStyle);
            GUI.matrix = previous;
        }

        private void DrawGuests()
        {
            Fill(new Rect(51, 126, 315, 514), Panel);
            GUI.Label(new Rect(68, 142, 160, 30), "Guest images", labelStyle);
            if (Button(new Rect(265, 143, 85, 30), "Refresh")) RefreshGuests();
            int limit = Math.Min(6, guests.Count - topGuest);
            for (int row = 0; row < limit; row++)
            {
                int index = topGuest + row;
                var guest = guests[index];
                int y = 184 + row * 34;
                if (Button(new Rect(68, y, 201, 29), guest.Label, !commandFocus && index == guestIndex))
                {
                    commandFocus = false;
                    guestIndex = index;
                }
                GUI.Label(new Rect(274, y + 3, 82, 23), guest.Location, mutedStyle);
            }

            Event e = Event.current;
            if (e.type == EventType.ScrollWheel && new Rect(51, 178, 315, 213).Contains(e.mousePosition))
            {
                topGuest = Mathf.Clamp(topGuest + Math.Sign(e.delta.y), 0, Math.Max(0, guests.Count - 6));
                e.Use();
            }

            if (Button(new Rect(68, 397, 92, 35), "Boot", !commandFocus)) Boot(guests[guestIndex]);
            if (Button(new Rect(167, 397, 90, 35), paused ? "Resume" : "Pause")) PauseOrResume();
            if (Button(new Rect(263, 397, 86, 35), "Stop")) End();

            GUI.Label(new Rect(68, 446, 240, 27), "Guest commands", labelStyle);
            var commands = Commands;
            for (int i = 0; i < commands.Length; i++)
            {
                int x = 68 + (i % 2) * 143;
                int y = 479 + (i / 2) * 39;
                if (Button(new Rect(x, y, 136, 33), commands[i], commandFocus && i == commandIndex))
                {
                    commandFocus = true;
                    commandIndex = i;
                    SendCommand(commands[i]);
                }
            }
        }

        private void DrawPc()
        {
            Fill(new Rect(383, 126, 845, 514), Panel);
            GUI.Label(new Rect(400, 142, 680, 28), active.Label, labelStyle);
            Rect screen = new Rect(498, 173, 610, 457.5f);
            Fill(screen, Terminal);
            if (pc.Texture != null)
                GUI.DrawTexture(screen, pc.Texture, ScaleMode.ScaleToFit);
            if (paused) return;
            Event input = Event.current;
            if (input.type == EventType.KeyDown || input.type == EventType.KeyUp)
            {
                pc.Key(input.keyCode, input.type == EventType.KeyDown);
                input.Use();
            }
            bool onScreen = screen.Contains(input.mousePosition);
            if (input.type == EventType.MouseUp && pointerButtons != 0 ||
                onScreen && (input.type == EventType.MouseDown ||
                input.type == EventType.MouseMove || input.type == EventType.MouseDrag))
            {
                int mask = input.button == 0 ? 1 : input.button == 1 ? 2 : 4;
                if (input.type == EventType.MouseDown) pointerButtons |= mask;
                if (input.type == EventType.MouseUp) pointerButtons &= ~mask;
                pc.Pointer(Mathf.RoundToInt(input.delta.x), Mathf.RoundToInt(input.delta.y), pointerButtons);
                input.Use();
            }
        }

        private void DrawTerminal()
        {
            Fill(new Rect(383, 126, 845, 514), Panel);
            GUI.Label(new Rect(400, 142, 600, 28), active == null ? "Serial terminal" : active.Label, labelStyle);
            if (Button(new Rect(1116, 142, 94, 30), "Clear")) terminal.Clear();
            Fill(new Rect(400, 181, 810, 394), Terminal);
            if (terminalRevision != terminal.Revision)
            {
                terminalRevision = terminal.Revision;
                terminalText = terminal.Tail(17);
            }
            GUI.Label(new Rect(412, 190, 785, 380),
                active == null ? "Choose a guest image, then press Boot." : terminalText, monoStyle);

            GUI.SetNextControlName("GuestCommand");
            captureKeyboard = GUI.GetNameOfFocusedControl() == "GuestCommand";
            Event e = Event.current;
            if (captureKeyboard && e.type == EventType.KeyDown &&
                (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
            {
                SendCommand(command);
                e.Use();
            }
            command = GUI.TextField(new Rect(400, 591, 659, 34), command, 512, fieldStyle);
            if (Button(new Rect(1071, 591, 139, 34), "Send")) SendCommand(command);
        }
    }
}
