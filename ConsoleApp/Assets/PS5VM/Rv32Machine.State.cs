using System.IO;

namespace Ps5Vm
{
    public sealed partial class Rv32Machine
    {
        internal bool IsEfi => efiApplication;

        internal void WriteState(BinaryWriter writer)
        {
            if (!Running)
                throw new InvalidDataException("Save state requires a running or paused RV32 guest.");

            byte flags = (byte)((efiApplication ? 1 : 0) | (efiWaitingForKey ? 2 : 0) | (waiting ? 4 : 0));
            writer.Write(flags);
            writer.Write(ProgramCounter);
            writer.Write(Cycles);
            writer.Write(timer);
            writer.Write(timerCompare);
            writer.Write(mstatus);
            writer.Write(mie);
            writer.Write(mip);
            writer.Write(mtvec);
            writer.Write(mscratch);
            writer.Write(mepc);
            writer.Write(mcause);
            writer.Write(mtval);
            writer.Write(reservation);
            writer.Write(privilege);
            foreach (uint value in registers)
                writer.Write(value);

            writer.Write(uartInput.Count);
            foreach (byte value in uartInput)
                writer.Write(value);
            writer.Write(efiInput.Count);
            foreach (uint value in efiInput)
                writer.Write(value);

            writer.Write(MemoryBytes);
            writer.Write(ram);
        }

        internal static Rv32Machine ReadState(BinaryReader reader, System.Action<byte> output)
        {
            byte flags = reader.ReadByte();
            if ((flags & ~7) != 0 || ((flags & 2) != 0 && (flags & 1) == 0))
                throw new InvalidDataException("The RV32 state has invalid machine flags.");

            var machine = new Rv32Machine(output)
            {
                efiApplication = (flags & 1) != 0,
                efiWaitingForKey = (flags & 2) != 0,
                waiting = (flags & 4) != 0,
                ProgramCounter = reader.ReadUInt32(),
                Cycles = reader.ReadUInt64(),
                timer = reader.ReadUInt64(),
                timerCompare = reader.ReadUInt64(),
                mstatus = reader.ReadUInt32(),
                mie = reader.ReadUInt32(),
                mip = reader.ReadUInt32(),
                mtvec = reader.ReadUInt32(),
                mscratch = reader.ReadUInt32(),
                mepc = reader.ReadUInt32(),
                mcause = reader.ReadUInt32(),
                mtval = reader.ReadUInt32(),
                reservation = reader.ReadUInt32(),
                privilege = reader.ReadUInt32(),
            };
            for (int i = 0; i < machine.registers.Length; i++)
                machine.registers[i] = reader.ReadUInt32();
            if (machine.privilege > 3 || machine.registers[0] != 0)
                throw new InvalidDataException("The RV32 state has invalid CPU registers.");

            int uartCount = ReadQueueLength(reader);
            for (int i = 0; i < uartCount; i++)
                machine.uartInput.Enqueue(reader.ReadByte());
            int efiCount = ReadQueueLength(reader);
            for (int i = 0; i < efiCount; i++)
                machine.efiInput.Enqueue(reader.ReadUInt32());

            if (reader.ReadInt32() != MemoryBytes)
                throw new InvalidDataException("The RV32 state uses an unsupported memory size.");
            int offset = 0;
            while (offset < MemoryBytes)
            {
                int count = reader.Read(machine.ram, offset, MemoryBytes - offset);
                if (count == 0)
                    throw new EndOfStreamException("The RV32 state ended inside guest memory.");
                offset += count;
            }
            return machine;
        }

        private static int ReadQueueLength(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > 4096)
                throw new InvalidDataException("The RV32 state has an invalid input queue.");
            return length;
        }
    }
}
