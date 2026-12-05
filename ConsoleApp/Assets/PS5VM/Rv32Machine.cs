// RV32IMA machine based on mini-rv32ima by Charles Lohr (MIT).
// See LICENSE-mini-rv32ima.txt for the full notice.
using System;
using System.Collections.Generic;

namespace Ps5Vm
{
    public sealed partial class Rv32Machine
    {
        public const int MemoryBytes = 64 * 1024 * 1024;
        public const uint RamBase = 0x80000000;
        private const uint UartBase = 0x10000000;
        private const uint TimerInterrupt = 1 << 7;
        private const uint InterruptEnabled = 1 << 3;
        private const uint PreviousInterruptEnabled = 1 << 7;
        private const uint InterruptCause = 0x80000007;

        private readonly byte[] ram = new byte[MemoryBytes];
        private readonly uint[] registers = new uint[32];
        private readonly Queue<byte> uartInput = new Queue<byte>();
        private readonly Queue<uint> efiInput = new Queue<uint>();
        private readonly Action<byte> uartOutput;
        private ulong timer;
        private ulong timerCompare;
        private uint mstatus, mie, mip, mtvec, mscratch, mepc, mcause, mtval;
        private uint reservation = uint.MaxValue;
        private uint privilege = 3;
        private bool waiting;
        private bool efiApplication;
        private bool efiWaitingForKey;
        private const uint EfiInvalidParameter = 0x80000002;
        private const uint EfiUnsupported = 0x80000003;
        private const uint EfiNotReady = 0x80000006;
        private const uint EfiSystemTable = RamBase + 0x1000;
        private const uint EfiTextProtocol = RamBase + 0x1100;
        private const uint EfiTextMode = RamBase + 0x1200;
        private const uint EfiInputProtocol = RamBase + 0x1300;
        private const uint EfiBootServices = RamBase + 0x1400;
        private const uint EfiWaitForKey = RamBase + 0x1500;
        private const uint EfiServices = RamBase + 0x2000;
        private const uint EfiFinalService = EfiServices + 13 * 4;

        public uint ProgramCounter { get; private set; } = RamBase;
        public ulong Cycles { get; private set; }
        public string StopReason { get; private set; }
        public bool Running => StopReason == null;
        public bool WaitingForEfiKey => efiWaitingForKey;

        public Rv32Machine(byte[] image, byte[] deviceTree, Action<byte> uartOutput) : this(uartOutput)
        {
            if (deviceTree == null || deviceTree.Length < 40 || deviceTree.Length > 65536 ||
                deviceTree[0] != 0xd0 || deviceTree[1] != 0x0d ||
                deviceTree[2] != 0xfe || deviceTree[3] != 0xed)
                throw new ArgumentException("Expected a valid flattened device tree header.");

            // The supplied device tree advertises the same 64 MiB board as mini-rv32ima.
            // Leave the same reserved tail so both default and guest-supplied DTBs work.
            int treeOffset = (MemoryBytes - 192 - deviceTree.Length) & ~7;
            if (image == null || image.Length < 4 || image.Length > treeOffset)
                throw new ArgumentException("Guest image must fit in the virtual machine RAM.");
            Buffer.BlockCopy(image, 0, ram, 0, image.Length);
            Buffer.BlockCopy(deviceTree, 0, ram, treeOffset, deviceTree.Length);
            registers[11] = RamBase + (uint)treeOffset;
        }

        public static Rv32Machine StartEfi(byte[] application, Action<byte> output)
        {
            var image = Rv32EfiImage.Load(application);
            var vm = new Rv32Machine(output) { efiApplication = true, ProgramCounter = image.EntryPoint };
            Buffer.BlockCopy(image.Bytes, 0, vm.ram, (int)(Rv32EfiImage.LoadAddress - RamBase), image.Bytes.Length);
            vm.registers[1] = EfiServices;
            vm.registers[2] = RamBase + MemoryBytes - 16u;
            vm.registers[10] = 1;
            vm.registers[11] = EfiSystemTable;

            // Console protocols exposed by this RV32 EFI application runner.
            vm.WriteRam(EfiSystemTable, 4, 0x20494249);
            vm.WriteRam(EfiSystemTable + 4, 4, 0x54535953);
            vm.WriteRam(EfiSystemTable + 8, 4, 0x00020000);
            vm.WriteRam(EfiSystemTable + 12, 4, 72);
            vm.WriteRam(EfiSystemTable + 32, 4, 1);
            vm.WriteRam(EfiSystemTable + 36, 4, EfiInputProtocol);
            vm.WriteRam(EfiSystemTable + 40, 4, 1);
            vm.WriteRam(EfiSystemTable + 44, 4, EfiTextProtocol);
            vm.WriteRam(EfiSystemTable + 48, 4, 1);
            vm.WriteRam(EfiSystemTable + 52, 4, EfiTextProtocol);
            vm.WriteRam(EfiSystemTable + 60, 4, EfiBootServices);
            for (uint service = 0; service < 9; service++)
                vm.WriteRam(EfiTextProtocol + 4 * service, 4, EfiServices + 4 * (service + 1));
            vm.WriteRam(EfiTextProtocol + 36, 4, EfiTextMode);
            vm.WriteRam(EfiTextMode, 4, 1);
            vm.WriteRam(EfiInputProtocol, 4, EfiServices + 10 * 4);
            vm.WriteRam(EfiInputProtocol + 4, 4, EfiServices + 11 * 4);
            vm.WriteRam(EfiInputProtocol + 8, 4, EfiWaitForKey);
            vm.WriteRam(EfiBootServices, 4, 0x544f4f42);
            vm.WriteRam(EfiBootServices + 4, 4, 0x56524553);
            vm.WriteRam(EfiBootServices + 8, 4, 0x00020000);
            vm.WriteRam(EfiBootServices + 12, 4, 76);
            vm.WriteRam(EfiBootServices + 60, 4, EfiServices + 12 * 4);
            vm.WriteRam(EfiBootServices + 72, 4, EfiServices + 13 * 4);
            return vm;
        }

        private Rv32Machine(Action<byte> output)
        {
            uartOutput = output ?? throw new ArgumentNullException(nameof(output));
        }

        private void RunEfiService(uint pc)
        {
            uint operation = (pc - EfiServices) / 4;
            if (operation == 0)
            {
                StopReason = $"EFI application returned 0x{registers[10]:X8}";
                return;
            }

            uint result = EfiUnsupported;
            if (operation == 2 || operation == 3)
            {
                uint address = registers[11];
                result = EfiInvalidParameter;
                for (int i = 0; i < 4096 && IsRam(address, 2); i++, address += 2)
                {
                    uint character = ReadRam(address, 2);
                    if (character == 0)
                    {
                        result = 0;
                        break;
                    }
                    if (operation == 2)
                        uartOutput(character < 128 ? (byte)character : (byte)'?');
                }
            }
            else if (operation == 4 && registers[11] == 0 &&
                IsRam(registers[12], 4) && IsRam(registers[13], 4))
            {
                WriteRam(registers[12], 4, 80);
                WriteRam(registers[13], 4, 25);
                result = 0;
            }
            else if (operation >= 10)
            {
                if (operation == 12 && registers[10] == 1
                    && IsRam(registers[11], 4) && ReadRam(registers[11], 4) == EfiWaitForKey
                    && IsRam(registers[12], 4) && efiInput.Count == 0)
                {
                    efiWaitingForKey = true;
                    return;
                }
                result = RunEfiInputService(operation);
            }

            registers[10] = result;
            ProgramCounter = registers[1];
        }

        private uint RunEfiInputService(uint operation)
        {
            uint target = registers[11];
            switch (operation)
            {
                case 10:
                    efiInput.Clear();
                    return 0;
                case 11:
                    if (!IsRam(target, 4)) return EfiInvalidParameter;
                    if (efiInput.Count == 0) return EfiNotReady;
                    WriteRam(target, 4, efiInput.Dequeue());
                    return 0;
                case 12:
                    uint index = registers[12];
                    if (registers[10] != 1 || !IsRam(target, 4) || !IsRam(index, 4)
                        || ReadRam(target, 4) != EfiWaitForKey)
                        return EfiInvalidParameter;
                    WriteRam(index, 4, 0);
                    return 0;
                case 13:
                    if (registers[10] != EfiWaitForKey) return EfiInvalidParameter;
                    return efiInput.Count == 0 ? EfiNotReady : 0;
                default:
                    return EfiUnsupported;
            }
        }

        public bool SendEfiKey(ushort scanCode, char character = '\0')
        {
            if (!efiApplication || !Running || efiInput.Count >= 4096 || (scanCode == 0 && character == '\0'))
                return false;
            efiInput.Enqueue(scanCode | (uint)character << 16);
            return true;
        }

        public bool SendInput(byte value)
        {
            if (efiApplication)
                return value == 27 ? SendEfiKey(0x17) : SendEfiKey(0, (char)value);
            if (uartInput.Count >= 4096)
                return false;

            uartInput.Enqueue(value);
            return true;
        }

        public int RunSlice(int instructions, uint elapsedMicroseconds)
        {
            if (instructions <= 0 || !Running || (efiWaitingForKey && efiInput.Count == 0))
                return 0;

            efiWaitingForKey = false;
            timer += elapsedMicroseconds;
            if (timerCompare != 0 && timer >= timerCompare)
            {
                waiting = false;
                mip |= TimerInterrupt;
            }
            else
                mip &= ~TimerInterrupt;

            if (waiting)
                return 0;
            int executed = 0;
            while (executed < instructions && Running && !waiting && !efiWaitingForKey)
            {
                if ((mip & mie & TimerInterrupt) != 0 &&
                    (privilege < 3 || (mstatus & InterruptEnabled) != 0))
                    Trap(InterruptCause, 0);
                if (!Running)
                    break;

                Execute();
                executed++;
                Cycles++;
            }
            return executed;
        }

        private static uint SignExtend(uint value, int bits)
        {
            int shift = 32 - bits;
            return unchecked((uint)((int)(value << shift) >> shift));
        }

        private bool IsRam(uint address, int width)
        {
            return address - RamBase <= MemoryBytes - (uint)width;
        }

        private uint ReadRam(uint address, int width)
        {
            int index = (int)(address - RamBase);
            uint value = ram[index];
            if (width >= 2)
                value |= (uint)ram[index + 1] << 8;
            if (width == 4)
                value |= (uint)ram[index + 2] << 16 | (uint)ram[index + 3] << 24;
            return value;
        }

        private void WriteRam(uint address, int width, uint value)
        {
            int index = (int)(address - RamBase);
            for (int i = 0; i < width; i++)
                ram[index + i] = (byte)(value >> (8 * i));
            if ((address & ~3u) == reservation)
                reservation = uint.MaxValue;
        }

        private uint ReadMmio(uint address)
        {
            switch (address)
            {
                case UartBase: return uartInput.Count > 0 ? uartInput.Dequeue() : 0u;
                case UartBase + 5: return 0x60u | (uartInput.Count > 0 ? 1u : 0u);
                case 0x11004000: return (uint)timerCompare;
                case 0x11004004: return (uint)(timerCompare >> 32);
                case 0x1100bff8: return (uint)timer;
                case 0x1100bffc: return (uint)(timer >> 32);
                default: return 0;
            }
        }

        private void WriteMmio(uint address, uint value)
        {
            switch (address)
            {
                case UartBase: uartOutput((byte)value); break;
                case 0x11004000: timerCompare = (timerCompare & 0xffffffff00000000UL) | value; break;
                case 0x11004004: timerCompare = ((ulong)value << 32) | (uint)timerCompare; break;
                case 0x11100000:
                    if (value == 0x5555)
                        StopReason = "Guest powered off";
                    else if (value == 0x7777)
                        StopReason = "Guest requested restart";
                    break;
            }
        }

        private uint ReadCsr(uint number)
        {
            switch (number)
            {
                case 0x300: return mstatus;
                case 0x301: return 0x40401101;
                case 0x304: return mie;
                case 0x305: return mtvec;
                case 0x340: return mscratch;
                case 0x341: return mepc;
                case 0x342: return mcause;
                case 0x343: return mtval;
                case 0x344: return mip;
                case 0xb00:
                case 0xc00: return (uint)Cycles;
                case 0xb80:
                case 0xc80: return (uint)(Cycles >> 32);
                case 0xc01: return (uint)timer;
                case 0xc81: return (uint)(timer >> 32);
                case 0xf11: return 0xff0ff0ff;
                default: return 0;
            }
        }

        private void WriteCsr(uint number, uint value)
        {
            switch (number)
            {
                case 0x300: mstatus = value; break;
                case 0x304: mie = value; break;
                case 0x305: mtvec = value; break;
                case 0x340: mscratch = value; break;
                case 0x341: mepc = value & ~3u; break;
                case 0x342: mcause = value; break;
                case 0x343: mtval = value; break;
                case 0x344: mip = value; break;
            }
        }

        private void Trap(uint cause, uint value)
        {
            uint vector = mtvec & ~3u;
            if ((mtvec & 3) == 1 && (cause & 0x80000000) != 0)
                vector += (cause & 0x7fffffff) * 4;

            if (!IsRam(vector, 4))
            {
                StopReason = $"Guest trap 0x{cause:X} at 0x{ProgramCounter:X8}";
                return;
            }

            mepc = ProgramCounter;
            mcause = cause;
            mtval = value;
            mstatus = (mstatus & ~(0x1800u | PreviousInterruptEnabled | InterruptEnabled)) |
                ((mstatus & InterruptEnabled) << 4) | (privilege << 11);
            privilege = 3;
            ProgramCounter = vector;
        }

        private static uint MultiplyDivide(int operation, uint left, uint right)
        {
            unchecked
            {
                int signedLeft = (int)left, signedRight = (int)right;
                bool signedOverflow = signedLeft == int.MinValue && signedRight == -1;
                switch (operation)
                {
                    case 0: return left * right;
                    case 1: return (uint)(((long)signedLeft * signedRight) >> 32);
                    case 2: return (uint)(((long)signedLeft * right) >> 32);
                    case 3: return (uint)(((ulong)left * right) >> 32);
                    case 4: return right == 0 ? uint.MaxValue :
                        signedOverflow ? left : (uint)(signedLeft / signedRight);
                    case 5: return right == 0 ? uint.MaxValue : left / right;
                    case 6: return right == 0 ? left :
                        signedOverflow ? 0 : (uint)(signedLeft % signedRight);
                    default: return right == 0 ? left : left % right;
                }
            }
        }

        private static uint Arithmetic(int operation, bool alternate, uint a, uint b)
        {
            int shift = (int)b & 31;
            unchecked
            {
                switch (operation)
                {
                    case 0: return alternate ? a - b : a + b;
                    case 1: return a << shift;
                    case 2: return (int)a < (int)b ? 1u : 0u;
                    case 3: return a < b ? 1u : 0u;
                    case 4: return a ^ b;
                    case 5: return alternate ? (uint)((int)a >> shift) : a >> shift;
                    case 6: return a | b;
                    default: return a & b;
                }
            }
        }

        private void Execute()
        {
            unchecked
            {
                uint pc = ProgramCounter;
                if (efiApplication && pc >= EfiServices && pc <= EfiFinalService && (pc & 3) == 0)
                {
                    RunEfiService(pc);
                    return;
                }
                if ((pc & 3) != 0) { Trap(0, pc); return; }
                if (!IsRam(pc, 4)) { Trap(1, pc); return; }

                uint code = ReadRam(pc, 4);
                uint opcode = code & 127;
                int rd = (int)(code >> 7) & 31, function = (int)(code >> 12) & 7;
                int rs1 = (int)(code >> 15) & 31, rs2 = (int)(code >> 20) & 31;
                uint a = registers[rs1], b = registers[rs2], next = pc + 4, result = 0;
                uint immediate = SignExtend(code >> 20, 12);
                switch (opcode)
                {
                    case 0x37: result = code & 0xfffff000; break;
                    case 0x17: result = pc + (code & 0xfffff000); break;
                    case 0x6f:
                        result = next;
                        next = pc + SignExtend(((code >> 31) << 20) | (code & 0xff000) |
                            ((code >> 9) & 0x800) | ((code >> 20) & 0x7fe), 21);
                        break;
                    case 0x67:
                        if (function != 0) { Trap(2, code); return; }
                        result = next;
                        next = (a + immediate) & ~1u;
                        break;
                    case 0x63:
                        bool take;
                        switch (function)
                        {
                            case 0: take = a == b; break;
                            case 1: take = a != b; break;
                            case 4: take = (int)a < (int)b; break;
                            case 5: take = (int)a >= (int)b; break;
                            case 6: take = a < b; break;
                            case 7: take = a >= b; break;
                            default: Trap(2, code); return;
                        }
                        if (take)
                            next = pc + SignExtend(((code >> 31) << 12) | ((code << 4) & 0x800) |
                                ((code >> 20) & 0x7e0) | ((code >> 7) & 0x1e), 13);
                        rd = 0;
                        break;
                    case 0x03:
                    {
                        uint address = a + immediate;
                        int sizeCode = function & 3;
                        if (sizeCode == 3 || function > 5) { Trap(2, code); return; }
                        int width = 1 << sizeCode;
                        if (IsRam(address, width))
                            result = ReadRam(address, width);
                        else if (address >= UartBase && address < 0x12000000)
                            result = ReadMmio(address);
                        else { Trap(5, address); return; }
                        if (function < 2)
                            result = SignExtend(result, 8 * width);
                        break;
                    }
                    case 0x23:
                    {
                        uint address = a + SignExtend((code >> 25) << 5 | (uint)rd, 12);
                        if (function > 2) { Trap(2, code); return; }
                        int width = 1 << function;
                        if (IsRam(address, width))
                            WriteRam(address, width, b);
                        else if (address >= UartBase && address < 0x12000000)
                            WriteMmio(address, b);
                        else { Trap(7, address); return; }
                        rd = 0;
                        break;
                    }
                    case 0x13:
                        result = Arithmetic(function, function == 5 && (code & 0x40000000) != 0,
                            a, immediate);
                        break;
                    case 0x33:
                        uint funct7 = code >> 25;
                        if (funct7 == 1)
                            result = MultiplyDivide(function, a, b);
                        else if (funct7 == 0 || (funct7 == 0x20 && (function == 0 || function == 5)))
                            result = Arithmetic(function, funct7 != 0, a, b);
                        else { Trap(2, code); return; }
                        break;
                    case 0x0f: rd = 0; break; // Single hart and interpreter have no cached instructions.
                    case 0x2f:
                        if (function != 2) { Trap(2, code); return; }
                        if (!TryAtomic(code >> 27, a, b, out result))
                            return;
                        break;
                    case 0x73:
                        if (!TrySystem(code, function, rs1, a, ref next, ref rd, out result))
                            return;
                        break;
                    default: Trap(2, code); return;
                }

                if (rd != 0)
                    registers[rd] = result;
                ProgramCounter = next;
            }
        }

        private bool TryAtomic(uint operation, uint address, uint data, out uint result)
        {
            result = 0;
            if ((address & 3) != 0 || !IsRam(address, 4))
            {
                Trap((address & 3) != 0 ? (operation == 2 ? 4u : 6u) :
                    (operation == 2 ? 5u : 7u), address);
                return false;
            }

            uint previous = ReadRam(address, 4);
            result = previous;
            switch (operation)
            {
                case 0: data += previous; break;
                case 1: break;
                case 2: reservation = address; return true;
                case 3:
                    result = reservation == address ? 0u : 1u;
                    reservation = uint.MaxValue;
                    if (result != 0) return true;
                    break;
                case 4: data ^= previous; break;
                case 8: data |= previous; break;
                case 12: data &= previous; break;
                case 16: data = (int)data < (int)previous ? data : previous; break;
                case 20: data = (int)data > (int)previous ? data : previous; break;
                case 24: data = Math.Min(data, previous); break;
                case 28: data = Math.Max(data, previous); break;
                default: Trap(2, 0); return false;
            }
            WriteRam(address, 4, data);
            return true;
        }

        private bool TrySystem(uint code, int operation, int source, uint value,
            ref uint next, ref int target, out uint result)
        {
            uint csr = code >> 20;
            result = 0;
            if (operation != 0 && operation != 4)
            {
                result = ReadCsr(csr);
                if (operation >= 5)
                    value = (uint)source;
                switch (operation & 3)
                {
                    case 1: WriteCsr(csr, value); break;
                    case 2: if (source != 0) WriteCsr(csr, result | value); break;
                    case 3: if (source != 0) WriteCsr(csr, result & ~value); break;
                }
                return true;
            }

            target = 0;
            switch (code)
            {
                case 0x00000073: Trap(privilege == 3 ? 11u : 8u, 0); return false;
                case 0x00100073: Trap(3, ProgramCounter); return false;
                case 0x10500073: waiting = true; return true;
                case 0x30200073:
                    privilege = (mstatus >> 11) & 3;
                    mstatus = (mstatus & ~(0x1800u | InterruptEnabled)) |
                        ((mstatus & PreviousInterruptEnabled) >> 4) | PreviousInterruptEnabled;
                    next = mepc;
                    return true;
                default: Trap(2, code); return false;
            }
        }
    }
}
