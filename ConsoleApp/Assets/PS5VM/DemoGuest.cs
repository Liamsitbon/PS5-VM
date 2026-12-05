using System.Collections.Generic;
using System.Text;

namespace Ps5Vm
{
    internal static class DemoGuest
    {
        // An original RV32 program writes its banner to the UART and echoes input until q.
        internal static byte[] Image()
        {
            var instructions = new List<uint> { 0x100002b7 };  // lui t0, 0x10000
            foreach (byte value in Encoding.ASCII.GetBytes(
                "PS5-VM guest self-test\r\n32-bit RISC-V CPU, 64 MiB of RAM\r\n" +
                "The guest echoes input. Send q to power off.\r\n\r\n"))
            {
                instructions.Add(((uint)value << 20) | 0x313); // addi t1, zero, value
                instructions.Add(0x00628023);                 // sb t1, 0(t0)
            }

            instructions.AddRange(new uint[] {
                0x0052c303, // poll: lbu t1, 5(t0)      UART line status
                0x00137313, //       andi t1, t1, 1
                0xfe030ce3, //       beq t1, zero, poll
                0x0002c303, //       lbu t1, 0(t0)
                0x07100393, //       li t2, 'q'
                0x00730663, //       beq t1, t2, stop
                0x00628023, //       sb t1, 0(t0)
                0xfe5ff06f, //       j poll
                0x111002b7, // stop: lui t0, 0x11100
                0x00005337, //       lui t1, 0x5
                0x55530313, //       addi t1, t1, 0x555
                0x0062a023, //       sw t1, 0(t0)      request guest shutdown
                0x0000006f  //       j .
            });

            var image = new byte[instructions.Count * 4];
            for (int i = 0; i < instructions.Count; i++)
                for (int j = 0; j < 4; j++)
                    image[i * 4 + j] = (byte)(instructions[i] >> (j * 8));
            return image;
        }
    }
}
