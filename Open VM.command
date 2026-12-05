#!/bin/bash
set -euo pipefail

cd -- "$(dirname -- "$0")"
export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"

selection=$(/usr/bin/osascript <<'APPLESCRIPT'
choose folder with prompt "Choose a folder prepared with OtherOS portable media"
POSIX path of result
APPLESCRIPT
) || exit 0

if [[ ! -f "$selection/vm/settings.json" ]]; then
    /usr/bin/osascript <<'APPLESCRIPT' || exit 0
display dialog "Create a guest with 4 CPUs, 4 GiB of memory and a 64 GiB virtual disk in the selected folder?" buttons {"Cancel", "Create VM"} default button "Create VM" cancel button "Cancel"
APPLESCRIPT
    python3 ps5_vm.py init "$selection"
fi

boot=$(/usr/bin/osascript <<'APPLESCRIPT'
set itemChoice to choose from list {"Installed system", "Installer ISO", "Custom EFI"} with prompt "Choose what to boot"
if itemChoice is false then error number -128
return item 1 of itemChoice
APPLESCRIPT
) || exit 0

case "$boot" in
    "Installed system") mode=disk ;;
    "Installer ISO") mode=installer ;;
    "Custom EFI") mode=efi ;;
esac

console=$(/usr/bin/osascript <<'APPLESCRIPT'
set itemChoice to choose from list {"Local window", "Local window and SSH", "SSH only"} with prompt "Choose how to connect"
if itemChoice is false then error number -128
return item 1 of itemChoice
APPLESCRIPT
) || exit 0

case "$console" in
    "Local window") display=window ;;
    "Local window and SSH") display=window-vnc ;;
    "SSH only") display=vnc ;;
esac

exec python3 ps5_vm.py run "$selection" --boot "$mode" --console "$display"
