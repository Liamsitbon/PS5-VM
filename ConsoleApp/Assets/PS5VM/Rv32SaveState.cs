using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Ps5Vm
{
    internal static class Rv32SaveState
    {
        private const ulong Signature = 0x3130535652355350; // PS5RVS01
        private const int DigestSize = 32;
        private const int MaximumLabelBytes = 2048;
        private const int MaximumTerminalBytes = 48 * 1024;
        private const int MaximumStateBytes = Rv32Machine.MemoryBytes + 128 * 1024;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal sealed class Entry
        {
            internal readonly string Path;
            internal readonly string Title;
            internal readonly DateTime CreatedUtc;
            internal readonly bool IsSelfTest;

            internal Entry(string path, string title, DateTime createdUtc, bool isSelfTest)
            {
                Path = path;
                Title = title;
                CreatedUtc = createdUtc;
                IsSelfTest = isSelfTest;
            }
        }

        internal sealed class Loaded
        {
            internal readonly Entry Description;
            internal readonly Rv32Machine Machine;
            internal readonly string Terminal;

            internal Loaded(Entry description, Rv32Machine machine, string terminal)
            {
                Description = description;
                Machine = machine;
                Terminal = terminal;
            }
        }

        internal static IReadOnlyList<Entry> List(string folder)
        {
            if (!Directory.Exists(folder))
                return Array.Empty<Entry>();

            var states = new List<Entry>();
            foreach (string entry in Directory.EnumerateFiles(folder, "*.rvstate")
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal).Take(64))
            {
                try
                {
                    using (var file = File.OpenRead(entry))
                    using (var reader = new BinaryReader(file))
                    {
                        CheckFileLength(file);
                        states.Add(ReadHeader(reader, entry));
                    }
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                    error is ArgumentException || error is InvalidDataException)
                {
                    // A damaged header should not prevent the other saved states from opening.
                }
            }
            return states;
        }

        internal static Entry Save(string folder, string title, bool isSelfTest, Rv32Machine machine, string terminal)
        {
            Directory.CreateDirectory(folder);
            DateTime created = DateTime.UtcNow;
            string name = created.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".rvstate";
            string destination = Path.Combine(folder, name);
            string pending = destination + ".partial";
            bool createdPending = false;
            try
            {
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var writer = new BinaryWriter(file, StrictUtf8, true))
                {
                    createdPending = true;
                    writer.Write(Signature);
                    writer.Write(created.Ticks);
                    writer.Write(isSelfTest);
                    WriteText(writer, title, MaximumLabelBytes);
                    WriteText(writer, terminal, MaximumTerminalBytes);
                    machine.WriteState(writer);
                    writer.Flush();

                    long contentLength = file.Length;
                    byte[] digest = ComputeDigest(file, contentLength);
                    writer.Write(digest);
                    writer.Flush();
                    file.Flush(true);
                }
                File.Move(pending, destination);
                return new Entry(destination, title, created, isSelfTest);
            }
            finally
            {
                if (createdPending && File.Exists(pending))
                    File.Delete(pending);
            }
        }

        internal static Loaded Load(string path, Action<byte> output)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(file, StrictUtf8, true))
            {
                CheckFileLength(file);
                long contentLength = file.Length - DigestSize;
                byte[] actual = ComputeDigest(file, contentLength);
                byte[] expected = reader.ReadBytes(DigestSize);
                if (expected.Length != DigestSize || !actual.SequenceEqual(expected))
                    throw new InvalidDataException("The save state checksum does not match.");

                file.Position = 0;
                Entry entry = ReadHeader(reader, path);
                string terminal = ReadText(reader, MaximumTerminalBytes);
                var machine = Rv32Machine.ReadState(reader, output);
                if (file.Position != contentLength || (entry.IsSelfTest && machine.IsEfi))
                    throw new InvalidDataException("The save state has an invalid layout.");
                return new Loaded(entry, machine, terminal);
            }
        }

        private static Entry ReadHeader(BinaryReader reader, string path)
        {
            if (reader.ReadUInt64() != Signature)
                throw new InvalidDataException("Unsupported RV32 save state format.");
            var created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            bool isSelfTest = reader.ReadBoolean();
            string title = ReadText(reader, MaximumLabelBytes);
            return new Entry(path, title, created, isSelfTest);
        }

        private static void CheckFileLength(FileStream file)
        {
            if (file.Length < Rv32Machine.MemoryBytes + DigestSize || file.Length > MaximumStateBytes)
                throw new InvalidDataException("The save state has an invalid length.");
        }

        private static void WriteText(BinaryWriter writer, string text, int maximum)
        {
            byte[] data = StrictUtf8.GetBytes(text);
            if (data.Length > maximum)
                throw new InvalidDataException("The save state contains an oversized text field.");
            writer.Write(data.Length);
            writer.Write(data);
        }

        private static string ReadText(BinaryReader reader, int maximum)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > maximum)
                throw new InvalidDataException("The save state contains an invalid text field.");
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length)
                throw new EndOfStreamException("The save state ended inside a text field.");
            return StrictUtf8.GetString(data);
        }

        private static byte[] ComputeDigest(FileStream file, long length)
        {
            using (var hash = SHA256.Create())
            {
                file.Position = 0;
                byte[] buffer = new byte[128 * 1024];
                long remaining = length;
                while (remaining > 0)
                {
                    int count = file.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0)
                        throw new EndOfStreamException("The save state ended before its checksum.");
                    hash.TransformBlock(buffer, 0, count, buffer, 0);
                    remaining -= count;
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return hash.Hash;
            }
        }
    }
}
