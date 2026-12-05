# PS5-VM

[Open the PS5 console project](ConsoleApp/README.md) for the Unity application and PlayStation 5 build instructions.

## Computer-hosted QEMU companion

Run a Windows or Linux installer, an installed guest, or a custom UEFI application on a macOS or Linux computer. Keep the installer, guest disk, UEFI state and optional TPM state on one mounted SSD or USB volume. Use the QEMU desktop window for local display and input, or connect a VNC viewer over SSH for remote keyboard, mouse and video.

The computer hosting QEMU provides CPU, RAM and graphics. A PS5 is not a host target, and the software does not emulate PS5 hardware. On a Mac with Apple Silicon, use ARM64 media with HVF for hardware acceleration. On a Linux computer, use same-architecture media with KVM. An x86-64 guest on Apple Silicon runs through TCG software emulation.

## Set up

You need Python 3.9 or later, QEMU with the guest architecture, and matching EDK II UEFI firmware. For Windows 11 or the optional TPM, install `swtpm`. On macOS, Homebrew provides the dependencies.

```sh
brew install qemu
brew install swtpm # optional
```

On Linux use the distro's QEMU system packages and matching firmware, commonly `ovmf` for x86-64 or `qemu-efi-aarch64` for ARM64. The QEMU build needs a window backend or VNC, according to your chosen console mode.

Use [OtherOS-For-PS5](https://github.com/Liamsitbon/OtherOS-For-PS5) to stage a guest folder. You can run `ps5_vm.py` directly or copy the launcher and CLI to a new directory on the portable volume.

```sh
./install.sh "/Volumes/Portable/PS5-VM"
```

## Boot and install

```sh
python3 ps5_vm.py init "/Volumes/Portable/Linux" --memory 4096 --cpus 4 --disk-size 32
python3 ps5_vm.py run "/Volumes/Portable/Linux" --boot installer --network nat --verify
python3 ps5_vm.py run "/Volumes/Portable/Linux" --boot disk
```

Inside the installer, select the virtual NVMe disk. After the installer finishes copying files and calls for a restart, shut down or stop the installer VM before relaunching in disk mode. You can pass `--no-reboot` on the installer command to stop automatically at its first restart. The disk grows as the guest writes to it. Keep the entire guest folder together when moving it and shut down before ejecting the drive. A newly staged custom EFI folder uses `init` followed by `run --boot efi`. EFI mode attaches the staged application as removable media and leaves the installed guest disk detached. Use EFI applications with the same CPU architecture as the staged folder.

On macOS you can double-click **Open VM.command**, choose a staged folder and select the boot and console modes. For a Windows 11 guest, initialize it with the CLI profile before opening it with the launcher.

### Windows 11 profile

Provide a matching Secure Boot-capable EDK II code/variables pair for the guest architecture. Use firmware variables with the keys required by your Windows installation if you want Secure Boot enabled. The profile enables persistent TPM 2.0 and checks the minimum virtual CPU, RAM and disk settings. For ARM64 with HVF, PS5-VM disables QEMU's optional TPM Physical Presence Interface when available to avoid an HVF memory mapping error. TPM 2.0 remains attached. Windows 11 installation and activation depend on your ISO, firmware, guest drivers and license. Use the architecture from your ISO download.

```sh
python3 ps5_vm.py init "/Volumes/Portable/Windows" --windows11 \
  --efi-code /path/to/secure-boot-code.fd --efi-vars /path/to/matching-vars.fd
python3 ps5_vm.py run "/Volumes/Portable/Windows" --boot installer --network nat
```

The guest starts offline by default. `--network nat` enables QEMU user-mode networking with no inbound port forwards. For guests with a VirtIO network driver use `--nic virtio-net-pci`. Use `--drivers /path/to/drivers.iso` to attach a read-only driver disc during setup or after installation. Keep the driver ISO on the external volume if you want to carry it with the guest. `--serial` attaches a guest serial console to the launching terminal if the guest has configured one. `inspect --verify` checks the media without launching QEMU.

## Remote video and input

Start with `--console vnc` for a remote-only VM or `--console window-vnc` for a local window and remote access together. QEMU creates a private Unix socket for the user that started it. The runner prints the address and a forwarding command.

From your remote computer, run the printed command with the host's SSH address and the account that launched the VM. The account needs permission to access its private socket, and the host's SSH server must allow the TCP-to-Unix socket forward.

```sh
ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:5905:/tmp/p5vm-EXAMPLE/console.sock USER@HOST
```

In a VNC viewer, connect to `127.0.0.1`, TCP port `5905`, on the remote computer. The viewer displays the guest and sends keyboard and pointer events. The host exposes the VM console through its authenticated SSH session. Share console access only with users you trust to interact with the guest.

[QEMU invocation and accelerators](https://www.qemu.org/docs/master/system/invocation.html) · [QEMU VNC security](https://www.qemu.org/docs/master/system/vnc-security.html) · [QEMU TPM device](https://www.qemu.org/docs/master/specs/tpm.html) · [Windows 11 requirements](https://learn.microsoft.com/en-us/windows/whats-new/windows-11-requirements)
