# PS5 VM console application

This Unity project runs guests inside the PlayStation 5 application process. The managed RV32IMA interpreter runs Linux and RV32 EFI applications. The optional Tiny386 plug-in adds a legacy x86 PC with local VGA and emulated PS/2 input.

## Run a guest

Open this directory as a Unity project. In the editor, choose **PS5 VM → Open Console Scene** and press **Play** for a development test. Select **Guest self-test → Boot** for the built-in interactive program. The self-test echoes input and shuts down on `q`.

To add the pinned Linux 6.8 RV32 no-MMU demo to the Unity project's application content, run:

```sh
python3 tools/prepare_guest.py
```

The script verifies the upstream archive's SHA-256. Select **Linux 6.8 RV32 → Boot** after refreshing. This guest automatically enters a BusyBox shell. Type a command and press Enter, or select a command from the on-screen list. Boot starts a fresh instance. In controller mode, use the left stick to select, confirm to boot or send, back to switch between the guest list and commands, square to pause, and triangle for Ctrl+C. The console controller mapping needs validation on a PS5 development kit.

## Guest media

The app lists flat RV32IMA no-MMU boot images named `*.bin`. The image loads at guest address `0x80000000`. The machine supplies a single hart, 64 MiB RAM, a serial UART, a CLINT timer and a power-control device. Put a same-name `.dtb` alongside a guest image to provide a matching device tree. Otherwise the app uses the supplied 64 MiB board tree.

The guest list reads the application content under `Assets/StreamingAssets/PS5VM` and the application's persistent `GuestMedia` folder. For external media exposed to the application by an authorized platform API, open **USB / SSD**, enter the mounted folder's absolute path and choose **Use folder**. The app remembers the selection and uses it after a restart. **Refresh** scans again when media is mounted, and **Use packaged default** restores the path from `Assets/StreamingAssets/PS5VM/media-root.txt` if the build supplies one.

You can put guest files in the mounted folder itself or create a `PS5VM` library containing one folder per guest. The app offers `.iso` installers and raw `.img` disks as separate boot selections. Select an installer to attach its matching disk, then select the disk to boot the installed guest. RV32 EFI apps can be loose `.efi` files, `EFI/BOOT/BOOTRISCV32.EFI`, or `esp/EFI/BOOT/BOOTRISCV32.EFI` in a guest folder. Access to physical USB or expansion M.2 media still requires validation on a PS5 development kit.

The **USB / SSD** panel shows details for the selected guest, including detected EFI architecture, raw disk size and sector alignment, or the raw disk paired with an installer.

## RV32 save states

Open **States** from the VM display, press F6 outside a text field, or hold Square and press Triangle on the configured controller. **Save current guest** saves the running or paused Linux, demo, or EFI session to application storage. Each state includes 64 MiB of guest RAM, the CPU and devices, pending input, and a serial preview. **Restore selected** opens the session paused. Choose **Resume** to continue. The legacy PC backend uses its writable disk image for persistence.

## Remote serial console

On a computer with Python 3 and OpenSSL, generate credentials for one installation:

```sh
python3 tools/prepare_remote.py /path/to/new/RemoteIdentity
```

Use the authorized app-data deployment workflow to place `remote.pfx` and `remote-password.txt` in the app's persistent `RemoteIdentity` directory. Keep those two files private. Copy `client-trust.pem` to the computers that will connect. Choose **Start remote** inside the application. It displays a session pairing code and listens on port 48290. **Allow remote input** enables commands for the active serial guest.

```sh
python3 tools/remote_console.py PS5_LAN_IP --trust /path/to/client-trust.pem --watch
python3 tools/remote_console.py PS5_LAN_IP --trust /path/to/client-trust.pem --interactive
```

The client authenticates the server certificate and prompts for the session code. The connection carries the serial console preview and, when locally enabled, guest keystrokes. Use it on your local network. Stop the remote console from the application to revoke the session. The legacy PC uses its local VGA display and input.

Use `--key left` to send the EFI Left key. In interactive mode, use `:up`, `:down`, `:left`, `:right`, `:enter`, `:escape`, `:tab`, or `:backspace`. Arrow keys require an active EFI guest. View-only sessions can read the preview while input is disabled on the console.

## Custom RV32 EFI application

The console can load an RV32 PE32 EFI application at base address `0x80200000` with a minimal virtual EFI system table. It supports text output, string testing, an 80×25 mode query, and basic keyboard input, including `ReadKeyStroke`, `CheckEvent`, and `WaitForEvent` for the console key event. Use the text field to send characters. The controller can send arrow keys, Enter and Escape. The runner executes in the guest interpreter and records the application's return status. Supported inputs use the RV32IMA instruction set and either the fixed preferred base or PE HIGHLOW relocations. PC EFI, EFI drivers and OS bootloaders require further firmware services and CPU backends.

Use LLVM with RISC-V support to assemble the included example:

```sh
clang --target=riscv32-unknown-elf -march=rv32ima -mabi=ilp32 -c examples/hello_efi.S -o hello.o
ld.lld -m elf32lriscv -Ttext=0x80201000 hello.o -o hello.elf
llvm-objcopy -O binary -j .text hello.elf hello.bin
python3 tools/pack_rv32_efi.py hello.bin "Assets/StreamingAssets/PS5VM/Hello RV32 EFI.efi"
```

Put your own `.efi` in a guest media folder to select it in the application. The wrapper takes a flat program with its entry point in the first instruction. The header layout uses the [UEFI system table specification](https://uefi.org/specs/UEFI/2.11/04_EFI_System_Table.html).

Build `examples/interactive_efi.S` with the same commands to try the virtual console's input. The example waits for Left and then `q`, prints the result, and returns. The verification runner can check the same program automatically using `--efi-input PATH`.

`dotnet run --project Verification -- --efi-state PATH` checks that the same example resumes with queued input and that a damaged save is rejected. Use `--inspect-media FILE` with the verification runner to see the same media details as the console app.

## Legacy PC and Windows media

The optional PC backend uses [Tiny386](https://github.com/hchunhui/tiny386/tree/d74b3a708d84f8598ad92615762168eeb56cd6cc). It emulates an i386/i586 PC, VGA, IDE storage and PS/2 keyboard and mouse. Use BIOS-compatible 16- or 32-bit media, such as suitable Windows 9x or XP editions. The upstream emulator reports support for legacy Windows versions. This integration's verification covers legacy BIOS startup, VGA output and keyboard input. A Windows installation and a PS5 native plug-in build still need verification. Modern Windows and PC UEFI require a different PC backend.

Configure CMake with your authorized PlayStation toolchain and build the `ps5vm_pc` target. Import the resulting library via the Unity PlayStation native plug-in workflow as `ps5vm_pc`. For a platform configuration that registers the functions by static link, build with `-DBUILD_SHARED_LIBS=OFF` and set the Unity scripting define `PS5VM_PC_STATIC`. Development host CMake builds use a shared library by default. The pinned Tiny386 source is fetched during configuration. See the dependency's repository for its BSD-3-Clause license and device sources.

Use the patched SeaBIOS and SeaVGABIOS from the [Tiny386 release archive](https://github.com/hchunhui/tiny386/releases) in `Assets/StreamingAssets/PS5VM/PCFirmware` as `bios.bin` and `vgabios.bin`. Stock QEMU BIOS images can differ from the firmware used by Tiny386. Supply your own guest OS media.

```sh
python3 tools/prepare_pc_guest.py /path/to/legacy-installer.iso /path/to/approved/new-guest-folder --gib 8
```

The app lists `.iso` and raw `.img` files in configured media folders. Booting an ISO attaches a same-name `.img` as the writable IDE disk if present. Boot the `.img` after installation. Keep both on a writable volume accessible to the app, and stop the guest before ejecting it. Use the original images for firmware and installers you trust.

## PlayStation 5 build

Use a Windows Unity Editor with the authorized **PlayStation 5 Build Support** module, matching Sony development SDK and your title's platform build settings. The project was prepared with Unity 2021.3.16f1. Use the compatible Unity Editor version supplied for your licensed SDK. Open and configure the title in the Editor before invoking the build script.

```powershell
.\build-ps5.ps1 -Unity 'C:\Program Files\Unity\Hub\Editor\<version>\Editor\Unity.exe'
```

The build script selects PS5 and uses the official Unity build pipeline. Install the resulting development package using your authorized development kit workflow. The available development environment validates the source and guest backends. PS5 deployment, external-volume access, controller mappings and console network permissions require tests on the development kit.

## Verification

Use the .NET 10 SDK to exercise the same managed interpreter independently of Unity. With the demonstration guest installed, the verification program boots Linux, sends shell commands over its virtual serial port, verifies their output and requests guest poweroff:

```sh
dotnet run --project Verification --configuration Release -- \
  "Assets/StreamingAssets/PS5VM/Linux 6.8 RV32.bin" Assets/StreamingAssets/PS5VM/default.dtb
```

Add `--linux-state` before the image path to save and restore Linux at the BusyBox shell before requesting poweroff.

The interpreter and default board follow [mini-rv32ima](https://github.com/cnlohr/mini-rv32ima/tree/84858f58cb41899705e2ff2d6ee3b2d5c0795bfe) by Charles Lohr under MIT. The optional Linux image comes from [mini-rv32ima-images](https://github.com/cnlohr/mini-rv32ima-images/tree/7da8c6e486b7d510426b5c2283cd338abcf04eb7). Unity's [PlayStation development page](https://unity.com/solutions/playstation) explains how to obtain the platform tools.
