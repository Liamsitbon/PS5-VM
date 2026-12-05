#!/usr/bin/env python3
"""Run portable Windows, Linux or UEFI guests on a macOS or Linux computer."""

import argparse
from contextlib import contextmanager, ExitStack
import fcntl
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shlex
import shutil
import stat
import subprocess
import tempfile
import time

ARCH = {
    "aarch64": {
        "machine": "virt", "firmware": ("edk2-aarch64-code.fd", "edk2-arm-vars.fd"),
        "efi": "BOOTAA64.EFI", "emulated_cpu": "cortex-a72", "tpm": "tpm-tis-device",
    },
    "x86_64": {
        "machine": "q35", "firmware": ("edk2-x86_64-code.fd", "edk2-i386-vars.fd"),
        "efi": "BOOTX64.EFI", "emulated_cpu": "max", "tpm": "tpm-tis",
    },
}
MANIFEST = "otheros-media.json"
SETTINGS = "settings.json"


def regular_file(path):
    if path.is_symlink() or not path.is_file():
        raise ValueError(f"Expected a regular file: {path}")
    return path


def read_small_json(path):
    with regular_file(path).open("rb") as source:
        data = source.read(4097)
    if len(data) > 4096:
        raise ValueError(f"Metadata file exceeds 4096 bytes: {path}")
    result = json.loads(data)
    if not isinstance(result, dict) or type(result.get("schema")) is not int or result["schema"] != 1:
        raise ValueError(f"Expected a schema-1 JSON object: {path}")
    return result


def read_media(directory, verify=False):
    media = read_small_json(directory / MANIFEST)
    architecture = media.get("architecture")
    if architecture not in tuple(ARCH):
        raise ValueError("Media architecture must be aarch64 or x86_64.")
    if media.get("kind") == "installer":
        relative = Path("installer.iso")
    elif media.get("kind") == "efi":
        relative = Path("esp", "EFI", "BOOT", ARCH[architecture]["efi"])
    else:
        raise ValueError("Media kind must be installer or efi.")
    if media.get("asset") != relative.as_posix():
        raise ValueError("Media asset does not match the portable layout.")
    asset = directory
    for part in relative.parts:
        asset = asset / part
        if asset.is_symlink():
            raise ValueError(f"Portable media cannot contain symlinks on the asset path: {asset}")
    size = regular_file(asset).stat().st_size
    digest = media.get("sha256")
    if type(media.get("bytes")) is not int or size <= 0 or size != media["bytes"]:
        raise ValueError("Media file size does not match the manifest.")
    if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
        raise ValueError("Media manifest requires a lowercase SHA-256.")
    if verify:
        sha256 = hashlib.sha256()
        with asset.open("rb") as stream:
            while chunk := stream.read(1024 * 1024):
                sha256.update(chunk)
        if sha256.hexdigest() != digest:
            raise ValueError("Media file SHA-256 does not match the manifest.")
    return media, asset


def program(name):
    executable = shutil.which(name)
    if not executable:
        raise ValueError(f"{name} was not found on PATH. See the README for dependencies.")
    return executable


def binaries(architecture):
    return program("qemu-system-" + architecture), program("qemu-img")


def firmware_pair(architecture, qemu):
    prefix = Path(qemu).resolve().parent.parent
    candidates = [
        prefix / "share/qemu", Path("/usr/share/qemu-efi-aarch64"),
        Path("/usr/share/edk2/aarch64"), Path("/usr/share/edk2/x64"),
        Path("/usr/share/AAVMF"), Path("/usr/share/OVMF"),
    ]
    if extra := os.environ.get("PS5_VM_FIRMWARE_DIR"):
        candidates.insert(0, Path(extra))
    pairs = {
        "aarch64": [ARCH[architecture]["firmware"], ("AAVMF_CODE.fd", "AAVMF_VARS.fd")],
        "x86_64": [ARCH[architecture]["firmware"], ("OVMF_CODE_4M.fd", "OVMF_VARS_4M.fd"),
                   ("OVMF_CODE.fd", "OVMF_VARS.fd")],
    }
    for directory in candidates:
        for code_name, vars_name in pairs[architecture]:
            code = directory / code_name
            variables = directory / vars_name
            if code.is_file() and variables.is_file():
                return code, variables
    raise ValueError("UEFI firmware pair was not found. Supply --efi-code and --efi-vars.")


def initialize(args):
    media, _ = read_media(args.directory, args.verify)
    architecture = media["architecture"]
    qemu, qemu_img = binaries(architecture)
    destination = args.directory / "vm"
    if destination.exists() or destination.is_symlink():
        raise ValueError(f"A VM already exists at {destination}.")
    if bool(args.efi_code) != bool(args.efi_vars):
        raise ValueError("Supply --efi-code and --efi-vars together.")
    if args.windows11:
        if args.memory < 4096 or args.cpus < 2 or args.disk_size < 64:
            raise ValueError("Windows 11 profile requires 4096 MiB RAM, 2 CPUs and 64 GiB disk.")
        if not args.efi_code:
            raise ValueError("For Windows 11, supply a Secure Boot-capable UEFI code/vars pair.")
        program("swtpm")

    code, variables = (args.efi_code, args.efi_vars) if args.efi_code else firmware_pair(architecture, qemu)
    for firmware in (code, variables):
        if not firmware.is_file() or firmware.stat().st_size == 0:
            raise ValueError(f"Invalid UEFI flash image: {firmware}")

    with tempfile.TemporaryDirectory(prefix=".vm-init-", dir=args.directory) as staging:
        creation = Path(staging) / "vm"
        creation.mkdir()
        shutil.copyfile(code, creation / "uefi-code.fd")
        shutil.copyfile(variables, creation / "uefi-vars.fd")
        subprocess.run(
            [qemu_img, "create", "-f", "qcow2", str(creation / "disk.qcow2"), f"{args.disk_size}G"],
            check=True,
        )
        settings = {
            "schema": 1, "architecture": architecture, "memory_mib": args.memory,
            "cpus": args.cpus, "disk_gib": args.disk_size, "tpm": args.tpm or args.windows11,
            "windows11": args.windows11,
        }
        (creation / SETTINGS).write_text(json.dumps(settings, indent=2) + "\n", encoding="utf-8")
        creation.rename(destination)
    print(f"Created portable VM: {destination}", flush=True)


def load_machine(directory, media):
    instance = directory / "vm"
    if instance.is_symlink() or not instance.is_dir():
        raise ValueError("VM directory is missing. Run the init command first.")
    settings = read_small_json(instance / SETTINGS)
    if settings.get("architecture") != media["architecture"]:
        raise ValueError("VM architecture does not match its media.")
    for key, lower, upper in (("memory_mib", 256, 262144), ("cpus", 1, 64), ("disk_gib", 1, 65536)):
        number = settings.get(key)
        if type(number) is not int or not lower <= number <= upper:
            raise ValueError(f"Invalid VM setting: {key}")
    for key in ("tpm", "windows11"):
        if type(settings.get(key)) is not bool:
            raise ValueError(f"Invalid VM setting: {key}")
    for name in ("uefi-code.fd", "uefi-vars.fd", "disk.qcow2"):
        regular_file(instance / name)
    return instance, settings


def accelerators(qemu):
    result = subprocess.run([qemu, "-accel", "help"], check=True, capture_output=True, text=True)
    return set(result.stdout.split())


def select_accel(qemu, architecture, requested):
    machine = platform.machine().lower()
    host_arch = {"arm64": "aarch64", "amd64": "x86_64"}.get(machine, machine)
    native = {"Darwin": "hvf", "Linux": "kvm"}.get(platform.system())
    available = accelerators(qemu)
    if requested == "auto":
        can_accelerate = architecture == host_arch and native in available
        if native == "kvm" and not os.access("/dev/kvm", os.R_OK | os.W_OK):
            can_accelerate = False
        return native if can_accelerate else "tcg"
    if requested not in available or (requested != "tcg" and (native != requested or host_arch != architecture)):
        raise ValueError(f"{requested} is unavailable for this host/guest combination.")
    return requested


def local_display(qemu, requested):
    result = subprocess.run([qemu, "-display", "help"], check=True, capture_output=True, text=True)
    available = result.stdout.split()
    choices = (requested,) if requested else ("cocoa", "gtk", "sdl")
    for display in choices:
        if display in available:
            return display
    raise ValueError("This QEMU build has no requested window backend. Use --console vnc or a graphical QEMU build.")


def qemu_value(path):
    return str(path).replace(",", ",,")


def disk_options(identifier, path, *, image_format="raw", read_only=False, media=None):
    options = f"if=none,id={identifier},format={image_format},file={qemu_value(path)}"
    if read_only:
        options += ",readonly=on"
    if media:
        options += f",media={media}"
    return ["-drive", options]


def command_line(qemu, args, asset, instance, settings, accelerator, vnc, tpm, runtime):
    architecture = settings["architecture"]
    profile = ARCH[architecture]
    machine = profile["machine"]
    if settings["windows11"] and architecture == "x86_64":
        machine += ",smm=on"
    command = [
        qemu, "-name", f"Portable {architecture} VM", "-machine", machine,
        "-accel", accelerator, "-cpu", "host" if accelerator != "tcg" else profile["emulated_cpu"],
        "-smp", str(settings["cpus"]), "-m", str(settings["memory_mib"]),
        "-monitor", "none", "-parallel", "none", "-serial", "stdio" if args.serial else "none",
        "-drive", f"if=pflash,unit=0,format=raw,readonly=on,file={qemu_value(instance / 'uefi-code.fd')}",
        "-drive", f"if=pflash,unit=1,format=raw,file={qemu_value(instance / 'uefi-vars.fd')}",
        "-device", "qemu-xhci,id=usb",
        "-device", "usb-kbd,bus=usb.0",
        "-device", "usb-tablet,bus=usb.0",
    ]
    if architecture == "aarch64":
        # Windows Setup can use the firmware framebuffer before a guest GPU driver loads.
        display_device = "ramfb" if settings["windows11"] else "virtio-gpu-pci"
        command += ["-device", display_device]
    if settings["windows11"] and architecture == "x86_64":
        command += ["-global", "driver=cfi.pflash01,property=secure,value=on"]
    if args.boot != "efi":
        command += disk_options("osdisk", instance / "disk.qcow2", image_format="qcow2")
        priority = 1 if args.boot == "disk" else 2
        command += ["-device", f"nvme,drive=osdisk,serial=PORTABLEVM01,bootindex={priority}"]
    if args.boot == "installer":
        command += disk_options("installer", asset, read_only=True, media="cdrom")
        command += ["-device", "usb-storage,drive=installer,bus=usb.0,bootindex=1,removable=on"]
    elif args.boot == "efi":
        esp = runtime / "esp"
        boot = esp / "EFI" / "BOOT"
        boot.mkdir(parents=True)
        shutil.copyfile(asset, boot / asset.name)
        command += disk_options("efimedia", f"fat:{esp}", read_only=True)
        command += ["-device", "usb-storage,drive=efimedia,bus=usb.0,bootindex=1,removable=on"]
    if args.drivers:
        command += disk_options("drivers", args.drivers, read_only=True, media="cdrom")
        command += ["-device", "usb-storage,drive=drivers,bus=usb.0,removable=on"]
    if args.console not in ("window", "window-vnc"):
        command += ["-display", "none"]
    else:
        command += ["-display", local_display(qemu, args.display)]
    if vnc:
        command += ["-vnc", f"unix:{vnc}"]
    if args.network == "offline":
        command += ["-nic", "none"]
    else:
        command += ["-nic", f"user,model={args.nic}"]
    if args.no_reboot:
        command += ["-no-reboot"]
    if tpm:
        device = profile["tpm"]
        tpm_options = f"{device},tpmdev=tpm0"
        if architecture == "aarch64" and accelerator == "hvf":
            properties = subprocess.run(
                [qemu, "-machine", "virt", "-device", f"{device},help"],
                check=True, capture_output=True, text=True,
            ).stdout
            if re.search(r"^  ppi=", properties, flags=re.MULTILINE):
                # QEMU's small PPI RAM mapping is not aligned for host pages on Apple Silicon.
                tpm_options += ",ppi=off"
        command += [
            "-chardev", f"socket,id=chrtpm,path={tpm}",
            "-tpmdev", "emulator,id=tpm0,chardev=chrtpm",
            "-device", tpm_options,
        ]
    return command


@contextmanager
def exclusive_run(instance):
    lock = instance / "run.lock"
    descriptor = os.open(lock, os.O_CREAT | os.O_NOFOLLOW | os.O_RDWR, 0o600)
    with os.fdopen(descriptor, "rb+") as stream:
        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
            raise ValueError("VM lock must be a regular file.")
        try:
            fcntl.flock(stream, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise ValueError("This portable VM is already running.") from error
        yield


@contextmanager
def start_tpm(instance, path):
    state = instance / "tpm"
    state.mkdir(mode=0o700, exist_ok=True)
    if state.is_symlink() or not state.is_dir():
        raise ValueError("TPM state must be a regular directory.")
    with subprocess.Popen(
        [program("swtpm"), "socket", "--tpm2", "--tpmstate", "dir=.",
         "--ctrl", f"type=unixio,path={path}"],
        cwd=state,
    ) as worker:
        try:
            for _ in range(100):
                if worker.poll() is not None:
                    raise ValueError(f"swtpm exited with status {worker.returncode}.")
                if path.is_socket():
                    break
                time.sleep(0.05)
            else:
                raise ValueError("swtpm timed out creating its socket.")
            yield path
        finally:
            if worker.poll() is None:
                worker.terminate()
                try:
                    worker.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    worker.kill()


def run_vm(args):
    media, asset = read_media(args.directory, args.verify)
    if args.boot != "disk" and args.boot != media["kind"]:
        raise ValueError(f"This folder has {media['kind']} media. Select --boot {media['kind']} or disk.")
    if args.drivers:
        args.drivers = regular_file(args.drivers.resolve(strict=True))
        if args.drivers.suffix.lower() != ".iso":
            raise ValueError("Driver media must be an ISO file.")
    instance, settings = load_machine(args.directory, media)
    qemu = program("qemu-system-" + settings["architecture"])
    accelerator = select_accel(qemu, settings["architecture"], args.accel)

    with exclusive_run(instance), ExitStack() as stack:
        runtime = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="p5vm-", dir="/tmp")))
        vnc = runtime / "console.sock" if args.console in ("vnc", "window-vnc") else None
        tpm = stack.enter_context(start_tpm(instance, runtime / "tpm.sock")) if settings["tpm"] else None
        command = command_line(qemu, args, asset, instance, settings, accelerator, vnc, tpm, runtime)
        print(f"Starting {settings['architecture']} with {accelerator} acceleration.", flush=True)
        if vnc:
            print(f"Private VNC socket: {vnc}", flush=True)
            print(f"Remote: ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:5905:{vnc} USER@HOST", flush=True)
        if args.verbose:
            print(shlex.join(command), flush=True)
        return subprocess.run(command).returncode


def bounded(integer, minimum, maximum):
    def parse(value):
        number = integer(value)
        if not minimum <= number <= maximum:
            raise argparse.ArgumentTypeError(f"expected {minimum} through {maximum}")
        return number
    return parse


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="action", required=True)
    create = actions.add_parser("init", help="Create a guest disk and firmware state in a staged media folder.")
    create.add_argument("--memory", type=bounded(int, 256, 262144), default=4096, metavar="MIB")
    create.add_argument("--cpus", type=bounded(int, 1, 64), default=4)
    create.add_argument("--disk-size", type=bounded(int, 1, 65536), default=64, metavar="GIB")
    create.add_argument("--efi-code", type=Path)
    create.add_argument("--efi-vars", type=Path)
    create.add_argument("--tpm", action="store_true", help="Enable a persistent TPM 2.0 device via swtpm.")
    create.add_argument("--windows11", action="store_true", help="Enable the Windows 11 hardware profile.")
    run = actions.add_parser("run", help="Boot an installer, EFI application or installed guest.")
    run.add_argument("--boot", choices=("disk", "installer", "efi"), default="disk")
    run.add_argument("--accel", choices=("auto", "hvf", "kvm", "tcg"), default="auto")
    run.add_argument("--console", choices=("window", "vnc", "window-vnc", "headless"), default="window")
    run.add_argument("--display", choices=("cocoa", "gtk", "sdl"), help="Select the local QEMU display backend.")
    run.add_argument("--network", choices=("offline", "nat"), default="offline")
    run.add_argument("--nic", choices=("e1000e", "virtio-net-pci"), default="e1000e")
    run.add_argument("--drivers", type=Path, metavar="ISO", help="Attach a read-only guest driver ISO.")
    run.add_argument("--serial", action="store_true")
    run.add_argument("--no-reboot", action="store_true", help="Stop the VM when the guest reboots.")
    run.add_argument("--verbose", action="store_true")
    inspect = actions.add_parser("inspect", help="Read media and VM settings without starting QEMU.")
    for action in (create, run, inspect):
        action.add_argument("directory", type=Path)
        action.add_argument("--verify", action="store_true", help="Verify SHA-256 before continuing.")

    args = parser.parse_args()
    try:
        args.directory = args.directory.resolve(strict=True)
        if args.action == "init":
            initialize(args)
        elif args.action == "run":
            return run_vm(args)
        else:
            media, _ = read_media(args.directory, args.verify)
            _, settings = load_machine(args.directory, media)
            print(json.dumps({"media": media, "vm": settings}, indent=2))
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(2, f"ps5-vm: {error}\n")
    except KeyboardInterrupt:
        return 130
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
