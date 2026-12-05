using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Ps5Vm
{
    internal sealed class NativePcGuest : IDisposable
    {
        private const int Width = 1024;
        private const int Height = 768;
#if PS5VM_PC_STATIC && !UNITY_EDITOR
        private const string Plugin = "__Internal";
#else
        private const string Plugin = "ps5vm_pc";
#endif

        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern int pcvm_open(string bios, string video, string disk, string iso);
        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern int pcvm_step();
        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern int pcvm_frame([Out] byte[] destination, int length);
        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern void pcvm_key(int pressed, int scanCode);
        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern void pcvm_mouse(int dx, int dy, int buttons);
        [DllImport(Plugin, CallingConvention = CallingConvention.Cdecl)]
        private static extern void pcvm_close();

        private static readonly int[] LetterCodes = {
            0x1e, 0x30, 0x2e, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26,
            0x32, 0x31, 0x18, 0x19, 0x10, 0x13, 0x1f, 0x14, 0x16, 0x2f, 0x11, 0x2d, 0x15, 0x2c
        };
        private readonly byte[] pixels = new byte[Width * Height * 4];
        private bool opened;
        internal Texture2D Texture { get; private set; }
        internal string StopReason { get; private set; }

        internal NativePcGuest(string firmware, string media, bool installer)
        {
            string bios = Path.Combine(firmware, "bios.bin");
            string video = Path.Combine(firmware, "vgabios.bin");
            if (!File.Exists(bios) || !File.Exists(video))
                throw new IOException("PCFirmware must contain bios.bin and vgabios.bin.");
            string disk = installer ? Path.ChangeExtension(media, ".img") : media;
            if (installer && !File.Exists(disk)) disk = null;
            if (!File.Exists(media) || new FileInfo(media).Length == 0 ||
                (disk != null && new FileInfo(disk).Length % 512 != 0))
                throw new IOException("PC guests need a readable ISO or a raw sector-aligned disk image.");

            try
            {
                if (pcvm_open(bios, video, disk, installer ? media : null) != 1)
                    throw new IOException("The PC backend could not open the selected firmware and media.");
                opened = true;
                Texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
                    { filterMode = FilterMode.Point };
                Texture.LoadRawTextureData(pixels);
                Texture.Apply(false);
            }
            catch (Exception error) when (error is DllNotFoundException || error is EntryPointNotFoundException ||
                error is BadImageFormatException)
            {
                Dispose();
                throw new NotSupportedException("The optional Tiny386 native plug-in is missing for this build.", error);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Step()
        {
            int result = pcvm_step();
            if (result != 1)
            {
                StopReason = result == 0 ? "PC guest powered off" : "PC backend stopped with an error";
                return;
            }
        }

        internal void Refresh()
        {
            if (StopReason == null && pcvm_frame(pixels, pixels.Length) == 1)
            {
                Texture.LoadRawTextureData(pixels);
                Texture.Apply(false);
            }
        }

        internal void Key(KeyCode key, bool down)
        {
            int code = ScanCode(key);
            if (StopReason == null && code != 0)
                pcvm_key(down ? 1 : 0, code);
        }

        internal void Pointer(int dx, int dy, int buttons)
        {
            if (StopReason == null)
                pcvm_mouse(dx, dy, buttons);
        }

        private static int ScanCode(KeyCode key)
        {
            if (key >= KeyCode.A && key <= KeyCode.Z)
                return LetterCodes[key - KeyCode.A];
            if (key >= KeyCode.Alpha1 && key <= KeyCode.Alpha9) return 2 + (key - KeyCode.Alpha1);
            if (key >= KeyCode.F1 && key <= KeyCode.F10) return 0x3b + (key - KeyCode.F1);
            switch (key)
            {
                case KeyCode.Escape: return 0x01;
                case KeyCode.Alpha0: return 0x0b;
                case KeyCode.Minus: return 0x0c;
                case KeyCode.Equals: return 0x0d;
                case KeyCode.Backspace: return 0x0e;
                case KeyCode.Tab: return 0x0f;
                case KeyCode.LeftBracket: return 0x1a;
                case KeyCode.RightBracket: return 0x1b;
                case KeyCode.Return: return 0x1c;
                case KeyCode.LeftControl: return 0x1d;
                case KeyCode.Semicolon: return 0x27;
                case KeyCode.Quote: return 0x28;
                case KeyCode.BackQuote: return 0x29;
                case KeyCode.LeftShift: return 0x2a;
                case KeyCode.Backslash: return 0x2b;
                case KeyCode.Comma: return 0x33;
                case KeyCode.Period: return 0x34;
                case KeyCode.Slash: return 0x35;
                case KeyCode.RightShift: return 0x36;
                case KeyCode.LeftAlt: return 0x38;
                case KeyCode.Space: return 0x39;
                case KeyCode.F11: return 0x57;
                case KeyCode.F12: return 0x58;
                case KeyCode.UpArrow: return 0xe048;
                case KeyCode.LeftArrow: return 0xe04b;
                case KeyCode.RightArrow: return 0xe04d;
                case KeyCode.DownArrow: return 0xe050;
                case KeyCode.Delete: return 0xe053;
                default: return 0;
            }
        }

        public void Dispose()
        {
            if (opened)
            {
                pcvm_close();
                opened = false;
            }
            if (Texture != null)
            {
                UnityEngine.Object.Destroy(Texture);
                Texture = null;
            }
        }
    }
}
