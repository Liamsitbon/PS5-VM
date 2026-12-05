using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Ps5Vm
{
    // Bounded serial text and common ANSI sequence handling for the guest console.
    public sealed class TerminalOutput
    {
        private const int MaxLines = 250;
        private const int MaxColumns = 160;
        private readonly Queue<string> lines = new Queue<string>();
        private readonly StringBuilder line = new StringBuilder();
        private enum Escape { None, Start, Csi, Osc, OscEnd }
        private Escape state;
        private int cursor;
        private int escapeLength;

        public int Revision { get; private set; }

        public void Clear()
        {
            lines.Clear();
            line.Clear();
            state = Escape.None;
            cursor = escapeLength = 0;
            Revision++;
        }

        public string Tail(int maximumLines)
        {
            if (lines.Count == 0)
                return line.ToString();
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - maximumLines))) + "\n" + line;
        }

        public void Write(byte value)
        {
            if (state != Escape.None)
            {
                ConsumeEscape(value);
                return;
            }
            switch (value)
            {
                case 27: state = Escape.Start; escapeLength = 0; return;
                case 13: cursor = 0; return;
                case 10:
                    lines.Enqueue(line.ToString());
                    if (lines.Count > MaxLines) lines.Dequeue();
                    line.Clear();
                    cursor = 0;
                    break;
                case 8:
                case 127:
                    cursor = Math.Max(0, cursor - 1);
                    return;
                case 9:
                    for (int i = 0; i < 4; i++) Put(' ');
                    break;
                default:
                    if (value < 32 || value > 126) return;
                    Put((char)value);
                    break;
            }
            Revision++;
        }

        private void Put(char character)
        {
            if (cursor >= MaxColumns) return;
            if (cursor < line.Length) line[cursor] = character;
            else line.Append(character);
            cursor++;
        }

        private void ConsumeEscape(byte value)
        {
            if (++escapeLength > 256)
            {
                state = Escape.None;
                return;
            }
            switch (state)
            {
                case Escape.Start:
                    state = value == '[' ? Escape.Csi : value == ']' ? Escape.Osc : Escape.None;
                    break;
                case Escape.Csi:
                    if (value >= 0x40 && value <= 0x7e) state = Escape.None;
                    break;
                case Escape.Osc:
                    state = value == 7 ? Escape.None : value == 27 ? Escape.OscEnd : Escape.Osc;
                    break;
                case Escape.OscEnd:
                    state = value == '\\' ? Escape.None : Escape.Osc;
                    break;
            }
        }
    }
}
