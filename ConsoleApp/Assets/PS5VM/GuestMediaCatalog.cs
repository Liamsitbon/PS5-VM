using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Ps5Vm
{
    internal static class GuestMediaCatalog
    {
        private const int MaximumFolders = 32;
        private const int MaximumGuests = 64;

        internal static IReadOnlyList<string> Find(string path, bool scanBundles)
        {
            var root = new DirectoryInfo(path);
            var guests = new List<string>();
            if (!root.Exists)
                return guests;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            AddFolder(root, scanBundles, guests, seen);
            if (!scanBundles)
                return guests;

            DirectoryInfo library = Child(root, "PS5VM");
            if (library != null)
                AddFolder(library, true, guests, seen);

            var parent = library ?? root;
            foreach (var bundle in parent.EnumerateDirectories()
                .Where(folder => IsPlainDirectory(folder) && IsGuestFolder(folder.Name))
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(folder => folder.Name, StringComparer.Ordinal)
                .Take(MaximumFolders))
            {
                if (guests.Count == MaximumGuests)
                    break;
                AddFolder(bundle, true, guests, seen);
            }
            return guests;
        }

        internal static string FindPairedDisk(string installer)
        {
            FileInfo requested = new FileInfo(Path.ChangeExtension(installer, ".img"));
            if (IsGuestFile(requested))
                return requested.FullName;

            var matches = requested.Directory.EnumerateFiles()
                .Where(file => string.Equals(file.Name, requested.Name, StringComparison.OrdinalIgnoreCase)
                    && IsGuestFile(file))
                .Take(2)
                .ToArray();
            if (matches.Length > 1)
                throw new IOException("More than one raw disk image matches the installer name.");
            return matches.Length == 1 ? matches[0].FullName : null;
        }

        internal static bool HasExtension(string path, string extension)
        {
            return string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
        }

        internal static string Describe(string path)
        {
            if (path == null)
                return "Built-in RV32 guest self-test";

            var file = new FileInfo(path);
            string size = file.Length.ToString("N0", CultureInfo.InvariantCulture) + " bytes";
            if (HasExtension(path, ".efi"))
                return size + " · " + Rv32EfiImage.DescribeHeader(path);
            if (HasExtension(path, ".img"))
                return size + (file.Length > 0 && file.Length % 512 == 0
                    ? " · Raw PC disk, 512-byte sectors" : " · Raw PC disks need at least one complete 512-byte sector");
            if (HasExtension(path, ".iso"))
            {
                string disk = FindPairedDisk(path);
                return size + (disk == null ? " · Installer with no matching raw disk" : " · Paired disk: " + Path.GetFileName(disk));
            }
            return size + " · Flat RV32 guest image";
        }

        private static void AddFolder(DirectoryInfo folder, bool searchEfi, List<string> guests, HashSet<string> seen)
        {
            foreach (var image in folder.EnumerateFiles().Where(IsGuestFile)
                .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(file => file.Name, StringComparer.Ordinal))
            {
                if (guests.Count == MaximumGuests)
                    break;
                if (seen.Add(image.FullName))
                    guests.Add(image.FullName);
            }

            if (searchEfi)
            {
                AddEfiFallback(folder, guests, seen);
                var esp = Child(folder, "esp");
                if (esp != null)
                    AddEfiFallback(esp, guests, seen);
            }
        }

        private static void AddEfiFallback(DirectoryInfo folder, List<string> guests, HashSet<string> seen)
        {
            if (guests.Count == MaximumGuests)
                return;
            var boot = Child(Child(folder, "EFI"), "BOOT");
            if (boot == null)
                return;
            foreach (var file in boot.EnumerateFiles())
            {
                if (string.Equals(file.Name, "BOOTRISCV32.EFI", StringComparison.OrdinalIgnoreCase)
                    && IsGuestFile(file) && seen.Add(file.FullName))
                {
                    guests.Add(file.FullName);
                    return;
                }
            }
        }

        private static DirectoryInfo Child(DirectoryInfo parent, string name)
        {
            return parent?.EnumerateDirectories()
                .FirstOrDefault(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)
                    && IsPlainDirectory(folder));
        }

        private static bool IsPlainDirectory(DirectoryInfo folder)
        {
            return folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0;
        }

        private static bool IsGuestFolder(string name)
        {
            return !name.StartsWith(".", StringComparison.Ordinal)
                && !string.Equals(name, "EFI", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "esp", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, "PCFirmware", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsGuestFile(FileInfo file)
        {
            return (HasExtension(file.Name, ".bin") || HasExtension(file.Name, ".efi")
                    || HasExtension(file.Name, ".img") || HasExtension(file.Name, ".iso"))
                && file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0
                && file.Length > 0;
        }
    }
}
