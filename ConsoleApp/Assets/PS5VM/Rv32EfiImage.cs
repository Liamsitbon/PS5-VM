using System;

namespace Ps5Vm
{
    internal sealed class Rv32EfiImage
    {
        internal const uint LoadAddress = 0x80200000;
        private const int MaxImageBytes = 16 * 1024 * 1024;

        internal readonly byte[] Bytes;
        internal readonly uint EntryPoint;

        private Rv32EfiImage(byte[] bytes, uint entryPoint)
        {
            Bytes = bytes;
            EntryPoint = entryPoint;
        }

        internal static Rv32EfiImage Load(byte[] file)
        {
            if (file == null || file.Length < 64 || Read16(file, 0) != 0x5a4d)
                throw new ArgumentException("Invalid EFI DOS header.");
            uint pe = Read32(file, 0x3c);
            if (Read32(file, pe) != 0x4550)
                throw new ArgumentException("Invalid EFI PE signature.");
            uint coff = Add(pe, 4);
            if (Read16(file, coff) != 0x5032)
                throw new ArgumentException("This EFI runner accepts RISC-V 32-bit PE images.");
            uint sections = Read16(file, Add(coff, 2));
            uint optionalSize = Read16(file, Add(coff, 16));
            uint optional = Add(coff, 20);
            if (sections == 0 || sections > 96 || optionalSize < 96 ||
                Read16(file, optional) != 0x10b || Read16(file, Add(optional, 68)) != 10)
                throw new ArgumentException("Expected an RV32 PE32 EFI application.");
            RequireRange(file, optional, optionalSize);

            uint entry = Read32(file, Add(optional, 16));
            uint preferred = Read32(file, Add(optional, 28));
            uint size = Read32(file, Add(optional, 56));
            uint headerSize = Read32(file, Add(optional, 60));
            if (size < 4096 || size > MaxImageBytes || headerSize > size || headerSize < 64 ||
                entry < headerSize || entry >= size || (entry & 3) != 0)
                throw new ArgumentException("EFI image layout is out of bounds.");
            var memory = new byte[size];
            Copy(file, 0, memory, 0, headerSize);

            uint section = Add(optional, optionalSize);
            RequireRange(file, section, sections * 40);
            for (uint i = 0; i < sections; i++, section += 40)
            {
                uint destination = Read32(file, section + 12);
                uint count = Read32(file, section + 16);
                uint virtualSize = Read32(file, section + 8);
                if (destination < headerSize)
                    throw new ArgumentException("EFI section overlaps headers.");
                RequireRange(memory, destination, Math.Max(count, virtualSize));
                if (count != 0)
                    Copy(file, Read32(file, section + 20), memory, destination, count);
            }

            if (preferred != LoadAddress)
                Relocate(memory, file, optional, optionalSize, unchecked(LoadAddress - preferred));
            return new Rv32EfiImage(memory, LoadAddress + entry);
        }

        private static void Relocate(byte[] memory, byte[] file, uint optional, uint optionalSize, uint delta)
        {
            if (optionalSize < 144 || Read32(file, Add(optional, 92)) <= 5)
                throw new ArgumentException("EFI image needs relocations or a fixed base of 0x80200000.");
            uint block = Read32(file, Add(optional, 136));
            uint remaining = Read32(file, Add(optional, 140));
            if (block == 0 || remaining < 8)
                throw new ArgumentException("EFI image has no relocation entries.");
            RequireRange(memory, block, remaining);
            while (remaining != 0)
            {
                if (remaining < 8)
                    throw new ArgumentException("Truncated EFI relocation block.");
                uint page = Read32(memory, block);
                uint blockSize = Read32(memory, block + 4);
                if (blockSize < 8 || blockSize > remaining || (blockSize & 1) != 0)
                    throw new ArgumentException("Invalid EFI relocation block size.");
                for (uint i = 8; i < blockSize; i += 2)
                {
                    uint item = Read16(memory, block + i);
                    uint kind = item >> 12;
                    if (kind == 0) continue;
                    if (kind != 3)
                        throw new ArgumentException("EFI image uses an unsupported relocation type.");
                    uint address = Add(page, item & 0xfff);
                    uint value = unchecked(Read32(memory, address) + delta);
                    for (int b = 0; b < 4; b++)
                        memory[(int)address + b] = (byte)(value >> (b * 8));
                }
                block += blockSize;
                remaining -= blockSize;
            }
        }

        private static uint Add(uint address, uint offset)
        {
            if (address > uint.MaxValue - offset)
                throw new ArgumentException("EFI address overflows.");
            return address + offset;
        }

        private static void RequireRange(byte[] bytes, uint offset, uint count)
        {
            if (offset > bytes.Length || count > (uint)bytes.Length - offset)
                throw new ArgumentException("EFI range exceeds the file or its guest memory.");
        }

        private static void Copy(byte[] file, uint source, byte[] memory, uint destination, uint count)
        {
            RequireRange(file, source, count);
            RequireRange(memory, destination, count);
            Buffer.BlockCopy(file, (int)source, memory, (int)destination, (int)count);
        }

        private static ushort Read16(byte[] bytes, uint address)
        {
            RequireRange(bytes, address, 2);
            int i = (int)address;
            return (ushort)(bytes[i] | bytes[i + 1] << 8);
        }

        private static uint Read32(byte[] bytes, uint address)
        {
            RequireRange(bytes, address, 4);
            int i = (int)address;
            return (uint)bytes[i] | (uint)bytes[i + 1] << 8 |
                (uint)bytes[i + 2] << 16 | (uint)bytes[i + 3] << 24;
        }
    }
}
