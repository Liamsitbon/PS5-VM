using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Ps5Vm;

internal static class Verify
{
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--efi")
            return CheckEfi(args[1]);
        if (args.Length == 2 && args[0] == "--efi-input")
            return CheckEfiInput(args[1]);
        if (args.Length == 2 && args[0] == "--efi-state")
            return CheckEfiState(args[1]);
        if (args.Length == 2 && args[0] == "--inspect-media")
        {
            Console.WriteLine(GuestMediaCatalog.Describe(args[1]));
            return 0;
        }
        if (args.Length == 2 && args[0] == "--list-media")
        {
            var paths = GuestMediaCatalog.Find(args[1], true);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(paths.Select(path => new {
                path,
                disk = GuestMediaCatalog.HasExtension(path, ".iso") ? GuestMediaCatalog.FindPairedDisk(path) : null
            })));
            return 0;
        }
        if (args.Length == 3 && args[0] == "--remote")
            return CheckRemote(args[1], args[2]);
        if (args.Length == 3 && args[0] == "--remote-efi")
            return CheckRemote(args[1], args[2], true);
        bool checkpointLinux = args.Length == 3 && args[0] == "--linux-state";
        if (checkpointLinux)
            args = args.Skip(1).ToArray();
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: Verification [--linux-state] IMAGE DTB | --efi[-input|-state] EFI | " +
                "--list-media FOLDER | --inspect-media FILE | --remote IDENTITY DTB | --remote-efi IDENTITY EFI");
            return 2;
        }

        byte[] deviceTree = File.ReadAllBytes(args[1]);
        if (!CheckSelfTest(deviceTree))
            return 1;

        var output = new StringBuilder();
        var line = new StringBuilder();
        var timer = Stopwatch.StartNew();
        long previous = 0;
        bool sent = false;
        int phase = 0;
        Action<byte> capture = value =>
        {
            output.Append((char)value);
            line.Append((char)value);
            if (value == 10)
            {
                Console.Write(line.ToString());
                line.Clear();
            }
        };
        var vm = new Rv32Machine(File.ReadAllBytes(args[0]), deviceTree, capture);

        for (int batch = 0; vm.Running && timer.Elapsed.TotalSeconds < 22; batch++)
        {
            long now = timer.ElapsedTicks * 1000000 / Stopwatch.Frequency;
            int executed = vm.RunSlice(32768, (uint)(now - previous));
            previous = now;
            if (executed == 0)
                System.Threading.Thread.Sleep(1);

            if (batch % 256 != 0)
                continue;

            string serial = output.ToString();
            if (!sent && serial.Contains("localhost login:"))
            {
                foreach (char value in "root\r")
                    vm.SendInput((byte)value);
                sent = true;
            }
            if (phase == 0 && serial.Contains("# "))
            {
                foreach (char value in "uname -m\r")
                    vm.SendInput((byte)value);
                phase = 1;
            }
            if (phase == 1 && serial.Contains("\nriscv32\r"))
            {
                foreach (char value in "echo APP_VM_COMMAND_OK\r")
                    vm.SendInput((byte)value);
                phase = 2;
            }
            if (phase == 2 && serial.Contains("\nAPP_VM_COMMAND_OK\r"))
            {
                if (checkpointLinux)
                {
                    var folder = Directory.CreateTempSubdirectory("ps5vm-linux-state-");
                    try
                    {
                        var state = Rv32SaveState.Save(folder.FullName, "Linux RV32", false, vm, serial);
                        vm = Rv32SaveState.Load(state.Path, capture).Machine;
                    }
                    finally
                    {
                        folder.Delete(recursive: true);
                    }
                    previous = timer.ElapsedTicks * 1000000 / Stopwatch.Frequency;
                    Console.WriteLine("Linux state restored at the BusyBox shell.");
                }
                foreach (char value in "poweroff -f\r")
                    vm.SendInput((byte)value);
                phase = 3;
            }
        }

        string result = output.ToString();
        Console.WriteLine($"\nPC=0x{vm.ProgramCounter:X8} cycles={vm.Cycles} reason={vm.StopReason}");
        return phase == 3 && result.Contains("\nriscv32\r") && result.Contains("\nAPP_VM_COMMAND_OK\r") &&
            vm.StopReason == "Guest powered off" ? 0 : 1;
    }

    private static int CheckEfi(string file)
    {
        var output = new StringBuilder();
        var vm = Rv32Machine.StartEfi(File.ReadAllBytes(file), value => output.Append((char)value));
        vm.RunSlice(50000, 1000);
        Console.WriteLine(output.ToString());
        Console.WriteLine(vm.StopReason);
        return output.ToString().Contains("Hello from RV32 EFI!") &&
            vm.StopReason == "EFI application returned 0x00000000" ? 0 : 1;
    }

    private static int CheckEfiInput(string file)
    {
        var output = new StringBuilder();
        var vm = Rv32Machine.StartEfi(File.ReadAllBytes(file), value => output.Append((char)value));
        vm.RunSlice(50000, 1000);
        ulong pausedCycles = vm.Cycles;
        if (!vm.WaitingForEfiKey || !output.ToString().Contains("Press Left, then q") ||
            vm.RunSlice(50000, 1000) != 0 || vm.Cycles != pausedCycles)
            return 1;
        if (!vm.SendEfiKey(4))
            return 1;
        vm.RunSlice(50000, 1000);
        if (!vm.WaitingForEfiKey || !vm.SendEfiKey(0, 'q'))
            return 1;
        vm.RunSlice(50000, 1000);
        Console.WriteLine(output.ToString());
        Console.WriteLine(vm.StopReason);
        return !vm.WaitingForEfiKey && output.ToString().Contains("EFI keyboard OK") &&
            vm.StopReason == "EFI application returned 0x00000000" ? 0 : 1;
    }

    private static int CheckEfiState(string file)
    {
        var directory = Directory.CreateTempSubdirectory("ps5vm-state-");
        try
        {
            var terminal = new TerminalOutput();
            var machine = Rv32Machine.StartEfi(File.ReadAllBytes(file), terminal.Write);
            machine.RunSlice(50000, 1000);
            if (!machine.WaitingForEfiKey || !machine.SendEfiKey(4))
                return 1;

            string preview = terminal.Tail(100);
            var state = Rv32SaveState.Save(directory.FullName, "Interactive EFI", false, machine, preview);
            var terminalAfterRestore = new TerminalOutput();
            var loaded = Rv32SaveState.Load(state.Path, terminalAfterRestore.Write);
            if (!loaded.Machine.WaitingForEfiKey || loaded.Machine.Cycles != machine.Cycles ||
                loaded.Machine.ProgramCounter != machine.ProgramCounter || loaded.Terminal != preview ||
                Rv32SaveState.List(directory.FullName).Single().Path != state.Path)
                return 1;

            loaded.Machine.RunSlice(50000, 1000);
            if (!loaded.Machine.WaitingForEfiKey || !loaded.Machine.SendEfiKey(0, 'q'))
                return 1;
            loaded.Machine.RunSlice(50000, 1000);
            if (!terminalAfterRestore.Tail(100).Contains("EFI keyboard OK") ||
                loaded.Machine.StopReason != "EFI application returned 0x00000000")
                return 1;

            using (var stateFile = File.Open(state.Path, FileMode.Open, FileAccess.ReadWrite))
            {
                stateFile.Position = stateFile.Length - 1;
                int original = stateFile.ReadByte();
                stateFile.Position--;
                stateFile.WriteByte((byte)(original ^ 1));
            }
            try
            {
                Rv32SaveState.Load(state.Path, _ => { });
                return 1;
            }
            catch (InvalidDataException error)
            {
                if (!error.Message.Contains("checksum"))
                    throw;
            }
            Console.WriteLine("RV32 state restored EFI execution and queued input. Corrupt state rejected.");
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static int CheckRemote(string identity, string guestFile, bool efi = false)
    {
        var terminal = new TerminalOutput();
        byte[] image = File.ReadAllBytes(guestFile);
        var vm = efi ? Rv32Machine.StartEfi(image, terminal.Write)
            : new Rv32Machine(DemoGuest.Image(), image, terminal.Write);
        using (var remote = new RemoteSerial(IPAddress.Loopback, 0, Path.Combine(identity, "remote.pfx"),
            File.ReadAllText(Path.Combine(identity, "remote-password.txt")).Trim()))
        {
            remote.SelectGuest(efi);
            Console.WriteLine($"{remote.Port} {remote.PairingCode}");
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed.TotalSeconds < 25)
            {
                remote.ApplyInput(vm, 4096);
                vm.RunSlice(10000, 2000);
                remote.Publish(terminal.Tail(20));
                string output = terminal.Tail(20);
                if (File.Exists(Path.Combine(identity, "allow-input")))
                    remote.InputAllowed = true;
                if (File.Exists(Path.Combine(identity, "finished")))
                {
                    bool passed = efi ? output.Contains("EFI keyboard OK") &&
                        vm.StopReason == "EFI application returned 0x00000000"
                        : output.Contains("REMOTE_ECHO_OK") && vm.StopReason == "Guest powered off";
                    return passed ? 0 : 1;
                }
                System.Threading.Thread.Sleep(2);
            }
            return 1;
        }
    }

    private static bool CheckSelfTest(byte[] deviceTree)
    {
        var terminal = new TerminalOutput();
        var vm = new Rv32Machine(DemoGuest.Image(), deviceTree, terminal.Write);
        vm.RunSlice(4096, 1000);
        foreach (char value in "TEST_INPUT\r\nq")
            vm.SendInput((byte)value);
        vm.RunSlice(4096, 1000);
        string output = terminal.Tail(12);
        bool passed = output.Contains("PS5-VM guest self-test") &&
            output.Contains("TEST_INPUT") && vm.StopReason == "Guest powered off";
        Console.WriteLine(passed ? "Built-in VM self-test passed." : output + "\n" + vm.StopReason);
        return passed;
    }
}
