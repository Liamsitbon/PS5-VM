using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
            private readonly Rv32SaveState.Loaded restored;
            internal bool IsSelfTest => restored?.Description.IsSelfTest ?? ImagePath == null;
            internal bool IsEfi => restored?.Machine.IsEfi ?? GuestMediaCatalog.HasExtension(ImagePath, ".efi");
            internal bool IsIso => GuestMediaCatalog.HasExtension(ImagePath, ".iso");
            internal bool IsPc => IsIso || GuestMediaCatalog.HasExtension(ImagePath, ".img");
            internal string MediaType => IsSelfTest ? "Self-test" : IsEfi ? "RV32 EFI" :
                IsIso ? "PC installer" : IsPc ? "PC raw disk" : "RV32 image";
            internal Guest(string label, string imagePath, string location)
            {
                Label = label;
                ImagePath = imagePath;
                Location = location;
            }

            internal Guest(Rv32SaveState.Loaded state)
            {
                restored = state;
                Label = state.Description.Title;
                Location = "Save state";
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
        private const int StatesPerPage = 7;
        private bool showingMedia, showingStates;
        private int stateSelection;
        private bool stateNavigationHeld;
        private IReadOnlyList<Rv32SaveState.Entry> savedStates = Array.Empty<Rv32SaveState.Entry>();
        private string externalMediaRoot = "";
        private string mediaRootDraft = "";
        private ushort controllerEfiKey;
        private string notice = "";
        private string command = "";
        private string terminalText = "";
        private Guest inspectedGuest;
        private string mediaDetails = "";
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
        private string SavedMediaRoot => Path.Combine(Application.persistentDataPath, "media-root.txt");
        private string SaveStateDirectory => Path.Combine(Application.persistentDataPath, "VmSaveStates");
        private string[] Commands => active?.IsEfi == true || active?.IsPc == true ? EfiCommands :
            active == null || active.IsSelfTest ? DemoCommands : LinuxCommands;

        private void Awake()
        {
            Application.targetFrameRate = 60;
            terminalFont = Resources.Load<Font>("IBMPlexMono-Regular");
            RefreshGuests();
        }

        private void RefreshGuests()
        {
            string selected = guests.Count > 0 ? guests[guestIndex].ImagePath : null;
            inspectedGuest = null;
            guests.Clear();
            guests.Add(new Guest("Guest self-test", null, "Built in"));
            try
            {
                AddGuests(MediaDirectory, "App content", false);
                AddGuests(Path.Combine(Application.persistentDataPath, "GuestMedia"), "App storage", true);
                string setting = File.Exists(SavedMediaRoot) ? SavedMediaRoot : Path.Combine(MediaDirectory, "media-root.txt");
                externalMediaRoot = File.Exists(setting) ? Encoding.UTF8.GetString(ReadLimited(setting, 2048)).Trim() : "";
                notice = "";
                if (externalMediaRoot.Length > 0)
                {
                    if (!Path.IsPathFullyQualified(externalMediaRoot))
                        throw new IOException("The configured USB or SSD folder must be an absolute path.");
                    if (!Directory.Exists(externalMediaRoot))
                        throw new IOException("The configured USB or SSD folder is unavailable.");
                    AddGuests(externalMediaRoot, "USB / SSD", true);
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is NotSupportedException)
            {
                notice = error.Message;
            }
            guestIndex = Math.Max(0, guests.FindIndex(guest => guest.ImagePath == selected));
            topGuest = 0;
            EnsureSelectionVisible();
        }

        private void AddGuests(string folder, string location, bool scanBundles)
        {
            foreach (string path in GuestMediaCatalog.Find(folder, scanBundles))
            {
                if (!guests.Exists(guest => guest.ImagePath == path))
                    guests.Add(new Guest(Path.GetFileName(path), path, location));
            }
        }

        private void SaveMediaRoot(bool clear)
        {
            try
            {
                if (clear)
                {
                    File.Delete(SavedMediaRoot);
                }
                else
                {
                    string path = mediaRootDraft.Trim();
                    if (!Path.IsPathFullyQualified(path))
                        throw new IOException("Enter an absolute path to a readable mounted folder.");
                    path = Path.GetFullPath(path);
                    if (!Directory.Exists(path))
                        throw new IOException("The USB or SSD folder is unavailable.");
                    File.WriteAllText(SavedMediaRoot, path, new UTF8Encoding(false));
                }
                RefreshGuests();
                showingMedia = false;
                captureKeyboard = false;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is NotSupportedException)
            {
                notice = error.Message;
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
                remote?.SelectGuest(guest.IsEfi);
                if (remote != null && guest.IsPc)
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
            if (vm == null || !vm.Running) return;
            string text = input ?? "";
            if (active?.IsEfi == true)
            {
                foreach (char value in text)
                    if (!vm.SendEfiKey(0, value)) return;
            }
            else
            {
                foreach (byte value in Encoding.ASCII.GetBytes(text))
                    if (!vm.SendInput(value)) return;
            }
            vm.SendInput(13);
            command = "";
        }

        private void OpenSaveStates()
        {
            showingMedia = false;
            showingStates = true;
            captureKeyboard = false;
            stateNavigationHeld = false;
            RefreshSaveStates();
        }

        private void RefreshSaveStates()
        {
            try
            {
                savedStates = Rv32SaveState.List(SaveStateDirectory);
                stateSelection = Mathf.Clamp(stateSelection, 0, Math.Max(0, savedStates.Count - 1));
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                notice = error.Message;
            }
        }

        private void SaveGuestState()
        {
            if (vm == null || !vm.Running || active == null)
                return;
            try
            {
                Rv32SaveState.Save(SaveStateDirectory, active.Label, active.IsSelfTest, vm, terminal.Tail(100));
                stateSelection = 0;
                RefreshSaveStates();
                notice = "Saved RV32 guest state";
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is InvalidDataException || error is NotSupportedException)
            {
                notice = error.Message;
            }
            finally
            {
                lastClock = Stopwatch.GetTimestamp();
            }
        }

        private void RestoreGuestState()
        {
            if (savedStates.Count == 0)
                return;
            try
            {
                var restored = Rv32SaveState.Load(savedStates[stateSelection].Path, terminal.Write);
                ClosePc();
                vm = restored.Machine;
                active = new Guest(restored);
                paused = true;
                terminal.Clear();
                foreach (byte value in Encoding.ASCII.GetBytes(restored.Terminal))
                    terminal.Write(value);
                command = "";
                commandIndex = 0;
                commandFocus = false;
                showingStates = false;
                captureKeyboard = false;
                lastClock = Stopwatch.GetTimestamp();
                if (remote != null)
                {
                    remote.InputAllowed = false;
                    remote.SelectGuest(restored.Machine.IsEfi);
                }
                notice = "Restored RV32 guest. Select Resume to continue.";
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is InvalidDataException)
            {
                notice = error.Message;
            }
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
            remote?.SelectGuest(false);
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
                remote.SelectGuest(vm?.IsEfi == true);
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
            if (vm != null && vm.Running)
            {
                if (!paused)
                    remote.ApplyInput(vm, 256);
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
            controllerEfiKey = 0;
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
            if (!captureKeyboard && (Input.GetKeyDown(KeyCode.F6) ||
                (Input.GetKey(KeyCode.JoystickButton2) && Input.GetKeyDown(KeyCode.JoystickButton3))))
            {
                if (showingStates) showingStates = false;
                else OpenSaveStates();
                return;
            }
            if (showingStates)
            {
                ReadSaveStateControls();
                return;
            }
            if (showingMedia)
            {
                if (Input.GetKeyDown(KeyCode.JoystickButton1))
                {
                    showingMedia = false;
                    captureKeyboard = false;
                }
                return;
            }
            if (active?.IsEfi == true && vm?.Running == true)
            {
                ReadEfiController();
                return;
            }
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

        private void ReadSaveStateControls()
        {
            if (Input.GetKeyDown(KeyCode.JoystickButton1))
            {
                showingStates = false;
                return;
            }
            float y = Input.GetAxisRaw("PS5 VM Stick Y");
            bool moved = Mathf.Abs(y) > 0.6f;
            if (moved && !stateNavigationHeld)
                stateSelection = Mathf.Clamp(stateSelection + (y > 0 ? -1 : 1), 0, Math.Max(0, savedStates.Count - 1));
            stateNavigationHeld = moved;
            if (Input.GetKeyDown(KeyCode.JoystickButton2)) SaveGuestState();
            if (Input.GetKeyDown(KeyCode.JoystickButton0)) RestoreGuestState();
        }

        private void ReadEfiController()
        {
            if (Input.GetKeyDown(KeyCode.JoystickButton2)) PauseOrResume();
            if (Input.GetKeyDown(KeyCode.JoystickButton3)) End();
            if (vm == null || paused) return;
            if (Input.GetKeyDown(KeyCode.JoystickButton0)) vm.SendInput(13);
            if (Input.GetKeyDown(KeyCode.JoystickButton1)) vm.SendEfiKey(0x17);

            float x = Input.GetAxisRaw("PS5 VM Stick X");
            float y = Input.GetAxisRaw("PS5 VM Stick Y");
            ushort scan = 0;
            if (Mathf.Abs(y) > 0.6f)
                scan = (ushort)(y > 0 ? 1 : 2);
            else if (Mathf.Abs(x) > 0.6f)
                scan = (ushort)(x > 0 ? 3 : 4);
            if (scan != 0 && scan != controllerEfiKey)
                vm.SendEfiKey(scan);
            controllerEfiKey = scan;
        }

        private static ushort EfiScanCode(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.UpArrow: return 1;
                case KeyCode.DownArrow: return 2;
                case KeyCode.RightArrow: return 3;
                case KeyCode.LeftArrow: return 4;
                case KeyCode.Escape: return 0x17;
                default: return 0;
            }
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
                $"TLS port {remote.Port}   ·   Pairing code {remote.PairingCode}   ·   {remote.AuthenticatedClients} connected";
            GUI.Label(new Rect(54, 88, 770, 26), subtitle, mutedStyle);
            if (Button(new Rect(467, 48, 161, 32), remote == null ? "Start remote" : "Stop remote"))
                ToggleRemote();
            if (remote != null && pc == null && Button(new Rect(637, 48, 179, 32),
                remote.InputAllowed ? "Disable remote input" : "Allow remote input"))
                remote.InputAllowed = !remote.InputAllowed;
            string status = pc != null ? pc.StopReason ?? (paused ? "Paused" : "Running") :
                vm == null ? "Ready" : !vm.Running ? vm.StopReason : paused ? "Paused" :
                vm.WaitingForEfiKey ? "Waiting for an EFI key" : "Running";
            GUI.Label(new Rect(840, 55, 380, 34), status, labelStyle);
            GUI.Label(new Rect(840, 89, 380, 23),
                pc != null ? "i386 / i586    •    128 MiB RAM" :
                vm == null ? "RV32IMA    •    64 MiB RAM" :
                $"PC 0x{vm.ProgramCounter:X8}    •    {vm.Cycles:N0} guest cycles", mutedStyle);

            DrawGuests();
            if (showingStates) DrawSaveStates();
            else if (showingMedia) DrawMediaSettings();
            else if (pc != null) DrawPc();
            else DrawTerminal();
            string controls = showingStates ? "Controller   Stick: select save   |   Confirm: restore   |   Square: save   |   Back: close" :
                active?.IsEfi == true && vm?.Running == true ?
                "EFI controls   Stick: arrow keys   |   Confirm: Enter   |   Back: Escape   |   Square: pause   |   Triangle: stop" :
                pc != null ?
                "Click the VGA display for mouse input   |   Controller: stick sends arrow keys, confirm sends Enter" :
                "Controller   Stick: select   |   Confirm: boot / send   |   Back: switch panel   |   Square: pause   |   Triangle: Ctrl+C";
            GUI.Label(new Rect(52, 661, 1180, 30), notice.Length > 0 ? notice : controls, mutedStyle);
            GUI.matrix = previous;
        }

        private void DrawGuests()
        {
            Fill(new Rect(51, 126, 315, 514), Panel);
            GUI.Label(new Rect(68, 142, 102, 30), "Guests", labelStyle);
            if (Button(new Rect(169, 143, 87, 30), "USB / SSD", showingMedia))
            {
                showingMedia = !showingMedia;
                showingStates = false;
                mediaRootDraft = externalMediaRoot;
                captureKeyboard = false;
            }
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

            var selected = guests[guestIndex];
            GUI.Label(new Rect(68, 440, 280, 23), $"{selected.MediaType}   ·   {selected.Location}", mutedStyle);
            var commands = Commands;
            if (commands.Length > 0)
                GUI.Label(new Rect(68, 468, 240, 27), "Guest commands", labelStyle);
            for (int i = 0; i < commands.Length; i++)
            {
                int x = 68 + (i % 2) * 143;
                int y = 502 + (i / 2) * 39;
                if (Button(new Rect(x, y, 136, 33), commands[i], commandFocus && i == commandIndex))
                {
                    commandFocus = true;
                    commandIndex = i;
                    SendCommand(commands[i]);
                }
            }
        }

        private void DrawMediaSettings()
        {
            Fill(new Rect(383, 126, 845, 514), Panel);
            GUI.Label(new Rect(400, 142, 600, 28), "External guest media", labelStyle);
            if (Button(new Rect(1116, 143, 94, 30), "Back"))
            {
                showingMedia = false;
                captureKeyboard = false;
                return;
            }

            GUI.Label(new Rect(400, 187, 800, 30), "Mounted USB or SSD folder", labelStyle);
            GUI.SetNextControlName("ExternalRoot");
            mediaRootDraft = GUI.TextField(new Rect(400, 226, 810, 35), mediaRootDraft, 512, fieldStyle);
            captureKeyboard = GUI.GetNameOfFocusedControl() == "ExternalRoot";
            if (Button(new Rect(400, 278, 154, 34), "Use folder", true)) SaveMediaRoot(false);
            if (Button(new Rect(564, 278, 208, 34), "Use packaged default")) SaveMediaRoot(true);
            GUI.Label(new Rect(400, 336, 810, 25), "PC installers use a matching .img file for the writable guest disk.", mutedStyle);
            GUI.Label(new Rect(400, 369, 810, 25), "Custom RV32 EFI apps can be loose .efi files or EFI/BOOT/BOOTRISCV32.EFI.", mutedStyle);
            GUI.Label(new Rect(400, 402, 810, 25), "Stop the guest before removing a drive with a writable disk image.", mutedStyle);
            var selected = guests[guestIndex];
            if (inspectedGuest != selected)
            {
                inspectedGuest = selected;
                try
                {
                    mediaDetails = GuestMediaCatalog.Describe(selected.ImagePath);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                    error is ArgumentException || error is NotSupportedException)
                {
                    mediaDetails = error.Message;
                }
            }
            GUI.Label(new Rect(400, 453, 810, 26), "Selected media", labelStyle);
            GUI.Label(new Rect(400, 484, 810, 25), selected.Label + "   ·   " + selected.Location, mutedStyle);
            GUI.Label(new Rect(400, 518, 810, 25), mediaDetails, mutedStyle);
        }

        private void DrawSaveStates()
        {
            Fill(new Rect(383, 126, 845, 514), Panel);
            GUI.Label(new Rect(400, 142, 600, 28), "RV32 save states", labelStyle);
            if (Button(new Rect(1116, 143, 94, 30), "Back"))
            {
                showingStates = false;
                return;
            }
            bool previousEnabled = GUI.enabled;
            GUI.enabled = previousEnabled && vm?.Running == true;
            if (Button(new Rect(400, 188, 161, 34), "Save current guest")) SaveGuestState();
            GUI.enabled = previousEnabled && savedStates.Count > 0;
            if (Button(new Rect(573, 188, 145, 34), "Restore selected", true)) RestoreGuestState();
            GUI.enabled = previousEnabled;
            if (savedStates.Count == 0)
            {
                GUI.Label(new Rect(400, 243, 800, 27), "No RV32 save states in app storage.", mutedStyle);
                return;
            }

            int first = (stateSelection / StatesPerPage) * StatesPerPage;
            int last = Math.Min(first + StatesPerPage, savedStates.Count);
            for (int index = first; index < last; index++)
            {
                var state = savedStates[index];
                int y = 244 + (index - first) * 40;
                if (Button(new Rect(400, y, 565, 33), state.Title, index == stateSelection))
                    stateSelection = index;
                GUI.Label(new Rect(975, y + 4, 225, 25), state.CreatedUtc.ToLocalTime().ToString("g"), mutedStyle);
            }
            if (first > 0 && Button(new Rect(400, 552, 133, 34), "Previous page"))
                stateSelection = first - StatesPerPage;
            if (last < savedStates.Count && Button(new Rect(546, 552, 133, 34), "Next page"))
                stateSelection = last;
            GUI.Label(new Rect(400, 595, 800, 25), "A restored guest starts paused. Each save contains the guest RAM.", mutedStyle);
        }

        private void DrawPc()
        {
            Fill(new Rect(383, 126, 845, 514), Panel);
            GUI.Label(new Rect(400, 142, 680, 28), active.Label, labelStyle);
            if (Button(new Rect(1116, 143, 94, 30), "States")) OpenSaveStates();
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
            if (Button(new Rect(1009, 142, 95, 30), "States")) OpenSaveStates();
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
            if (active?.IsEfi == true && vm?.Running == true && e.type == EventType.KeyDown)
            {
                ushort scan = EfiScanCode(e.keyCode);
                if (scan != 0 && (scan == 0x17 || !captureKeyboard))
                {
                    vm.SendEfiKey(scan);
                    e.Use();
                }
            }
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
