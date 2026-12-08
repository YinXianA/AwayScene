using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VideoGuardApp
{
    public sealed class DisplayInfo
    {
        public string Id { get; private set; }
        public string DeviceName { get; private set; }
        public string Name { get; private set; }
        public int Number { get; private set; }
        public bool IsPrimary { get; private set; }
        public Rectangle Bounds { get; private set; }

        public static List<DisplayInfo> GetActive()
        {
            var result = new List<DisplayInfo>();
            var idCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var numbers = new HashSet<int>();
            const string displayPrefix = @"\\.\DISPLAY";
            foreach (Screen screen in Screen.AllScreens)
            {
                string deviceName = screen.DeviceName;
                var display = new DisplayInfo { DeviceName = deviceName, IsPrimary = screen.Primary, Bounds = screen.Bounds };
                int number;
                if (deviceName.StartsWith(displayPrefix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(deviceName.Substring(displayPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                    number > 0 && numbers.Add(number))
                    display.Number = number;

                // Mirroring can attach more than one physical monitor to one GDI surface.
                // Pick the same active interface regardless of driver enumeration order.
                DisplayDevice device;
                for (uint i = 0; ; i++)
                {
                    device = new DisplayDevice { Size = (uint)Marshal.SizeOf(typeof(DisplayDevice)) };
                    if (!EnumDisplayDevices(deviceName, i, ref device, 1 /* EDD_GET_DEVICE_INTERFACE_NAME */)) break;
                    if ((device.Flags & 1) == 0 || String.IsNullOrEmpty(device.InterfacePath)) continue;
                    if (display.Id != null && StringComparer.OrdinalIgnoreCase.Compare(display.Id, device.InterfacePath) <= 0) continue;
                    display.Id = device.InterfacePath;
                    display.Name = device.Description;
                }
                if (display.Id != null)
                {
                    display.Name = ReadModelName(display.Id) ?? display.Name;
                    int count;
                    idCounts.TryGetValue(display.Id, out count);
                    idCounts[display.Id] = count + 1;
                }
                result.Add(display);
            }

            int nextNumber = 1;
            foreach (DisplayInfo display in result)
            {
                if (display.Id == null || idCounts[display.Id] > 1)
                    display.Id = "GDI:" + display.DeviceName;
                if (display.Number == 0)
                {
                    while (numbers.Contains(nextNumber)) nextNumber++;
                    display.Number = nextNumber++;
                }
                if (String.IsNullOrWhiteSpace(display.Name)) display.Name = "显示器";
            }
            result.Sort((left, right) => left.Number.CompareTo(right.Number));
            return result;
        }

        private static string ReadModelName(string interfacePath)
        {
            // A driver's generic monitor name often conceals the model stored in the EDID.
            string[] parts = interfacePath.Split('#');
            if (parts.Length < 4 || !String.Equals(parts[0], @"\\?\DISPLAY", StringComparison.OrdinalIgnoreCase))
                return null;
            string path = @"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + parts[1] + "\\" + parts[2] + @"\Device Parameters";
            byte[] edid;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(path))
                    edid = key == null ? null : key.GetValue("EDID") as byte[];
            }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
            if (edid == null || edid.Length < 128) return null;
            for (int offset = 54; offset < 126; offset += 18)
            {
                if (edid[offset] != 0 || edid[offset + 1] != 0 || edid[offset + 2] != 0 || edid[offset + 3] != 0xfc)
                    continue;
                int count = 0;
                while (count < 13 && edid[offset + 5 + count] >= 32 && edid[offset + 5 + count] <= 126) count++;
                string name = Encoding.ASCII.GetString(edid, offset + 5, count).Trim();
                if (name.Length > 0) return name;
            }
            return null;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayDevice
        {
            internal uint Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
            internal uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string InterfacePath;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string RegistryPath;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice display, uint flags);
    }
}
