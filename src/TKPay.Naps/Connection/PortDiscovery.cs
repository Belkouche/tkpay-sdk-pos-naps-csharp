using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using TKPay.Naps.Models;

namespace TKPay.Naps.Connection;

/// <summary>
/// Finds the terminal's USB serial port: an Ingenico Lane/3000 (USB vendor id 0x0B00, falling
/// back to a CDC-ACM device), or a Sunmi P2 (manufacturer "SUNMI" or vendor id 0x05C6).
/// <see cref="FindIngenicoPort"/> scans as follows:
/// <list type="bullet">
/// <item>Windows: scans the registry for USB serial ports with Ingenico VID.</item>
/// <item>macOS: finds /dev/cu.usbmodem* via ioreg.</item>
/// <item>Linux: finds /dev/ttyACM* with a matching VID in sysfs.</item>
/// </list>
/// </summary>
public static class PortDiscovery
{
    /// <summary>Ingenico USB vendor id (0x0B00 = 2816).</summary>
    public const int IngenicoVendorId = 0x0B00;

    /// <summary>
    /// USB vendor id of a Sunmi P2 (0x05C6 = 1478, Qualcomm, the chip maker). A live P2
    /// enumerated as manufacturer "SUNMI", vendor 05c6, product 901f. Other Qualcomm devices
    /// (phones, laptop 4G modems) share this id.
    /// </summary>
    public const int SunmiVendorId = 0x05C6;

    /// <summary>
    /// Locate the Ingenico Lane/3000 serial port, or <c>null</c> if none is found.
    /// Prefers a device matching VID 0x0B00; otherwise falls back to the first
    /// CDC-ACM device present.
    /// </summary>
    public static string? FindIngenicoPort()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return FindOnMacOs();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return FindOnWindows();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return FindOnLinux();
        return null;
    }

    private static string? FindOnMacOs()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("ioreg", "-r -c IOUSBHostDevice -l")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);

            foreach (var block in output.Split(new[] { "+-o " }, StringSplitOptions.None))
            {
                if (!block.Contains("\"idVendor\" = 2816") && !block.Contains("INGENICO"))
                    continue;
                var match = Regex.Match(block, "\"IOCalloutDevice\"\\s*=\\s*\"([^\"]+)\"");
                if (match.Success) return match.Groups[1].Value;
                match = Regex.Match(block, "cu\\.usbmodem\\S+");
                if (match.Success) return "/dev/" + match.Value.TrimEnd(',', '"');
            }
        }
        catch { /* ioreg not available or failed */ }

        // Fallback: newest cu.usbmodem (CDC-ACM) device
        try
        {
            return Directory.GetFiles("/dev/", "cu.usbmodem*")
                .OrderByDescending(File.GetLastWriteTime)
                .FirstOrDefault();
        }
        catch { return null; }
    }

#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    private static string? FindOnWindows()
    {
        // Scan the registry for USB serial ports with the Ingenico VID.
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (key == null) return null;

            foreach (var vidPid in key.GetSubKeyNames())
            {
                if (vidPid.IndexOf("VID_0B00", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                using var vidKey = key.OpenSubKey(vidPid);
                if (vidKey == null) continue;
                foreach (var serial in vidKey.GetSubKeyNames())
                {
                    using var devKey = vidKey.OpenSubKey(serial + @"\Device Parameters");
                    if (devKey?.GetValue("PortName") is string portName)
                        return portName;
                }
            }
        }
        catch { /* registry access failed */ }

        // Fallback: first available COM port
        return SerialPort.GetPortNames().FirstOrDefault();
    }

    private static string? FindOnLinux()
    {
        // Check /sys/class/tty/ttyACM*/device/uevent for VID 0B00.
        try
        {
            foreach (var dir in Directory.GetDirectories("/sys/class/tty/", "ttyACM*"))
            {
                var ueventPath = Path.Combine(dir, "device", "uevent");
                if (!File.Exists(ueventPath)) continue;
                var uevent = File.ReadAllText(ueventPath);
                if (uevent.IndexOf("0B00", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "/dev/" + Path.GetFileName(dir);
            }
        }
        catch { /* sysfs not available */ }

        // Fallback: first CDC-ACM device
        try
        {
            return Directory.GetFiles("/dev/", "ttyACM*").FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>List all available serial ports.</summary>
    public static string[] ListPorts()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            try
            {
                var devPorts = Directory.GetFiles("/dev/", "cu.usbmodem*")
                    .Concat(Directory.GetFiles("/dev/", "cu.usbserial*"))
                    .ToArray();
                return devPorts.Length > 0 ? devPorts : SerialPort.GetPortNames();
            }
            catch { /* fallthrough */ }
        }
        return SerialPort.GetPortNames();
    }

    /// <summary>
    /// Select the Ingenico port from a caller-supplied list of candidates —
    /// the pure selection logic used by <see cref="FindIngenicoPort"/>, exposed
    /// for testing and for callers holding their own enumeration.
    /// A candidate matches when its vendor id equals <see cref="IngenicoVendorId"/>;
    /// otherwise the first CDC-ACM candidate (usbmodem / ttyACM) is used; otherwise
    /// <c>null</c>.
    /// </summary>
    public static string? SelectIngenicoPort(IEnumerable<SerialPortCandidate> candidates)
    {
        var list = candidates as IReadOnlyList<SerialPortCandidate> ?? candidates.ToList();

        foreach (var c in list)
            if (c.VendorId == IngenicoVendorId)
                return c.PortName;

        foreach (var c in list)
            if (IsCdcAcm(c.PortName) && !IsSunmi(c))
                return c.PortName;

        return null;
    }

    /// <summary>
    /// A Sunmi port: manufacturer "SUNMI", or the Sunmi vendor id (0x05C6).
    /// </summary>
    public static bool IsSunmi(SerialPortCandidate c) =>
        (c.Manufacturer?.IndexOf("sunmi", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0
        || c.VendorId == SunmiVendorId;

    /// <summary>
    /// Select the Sunmi port from a list of candidates: manufacturer "SUNMI" first, then vendor id
    /// 0x05C6. No fallback to any other port, which could be an Ingenico.
    /// </summary>
    public static string? SelectSunmiPort(IEnumerable<SerialPortCandidate> candidates)
    {
        var list = candidates as IReadOnlyList<SerialPortCandidate> ?? candidates.ToList();
        foreach (var c in list)
            if ((c.Manufacturer?.IndexOf("sunmi", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
                return c.PortName;
        foreach (var c in list)
            if (c.VendorId == SunmiVendorId)
                return c.PortName;
        return null;
    }

    /// <summary>Locate a Sunmi connected over USB, or <c>null</c> if none is found.</summary>
    public static string? FindSunmiPort() => SelectSunmiPort(ListCandidates());

    /// <summary>
    /// Choose the port and the terminal to drive on it. A '!' may crash a Sunmi's payment app, so
    /// <see cref="SerialDevice.Auto"/> picks a Sunmi only on its identity, an Ingenico on its vendor
    /// id (or, with no terminal identified, the first CDC-ACM port that is not a Sunmi), and fails
    /// when both terminals are present.
    /// </summary>
    /// <param name="candidates">The serial ports present (see <see cref="ListCandidates"/>).</param>
    /// <param name="portName">Port set in the config, or <c>null</c> to discover it.</param>
    /// <param name="device">Terminal set in the config.</param>
    /// <exception cref="InvalidOperationException">No port found, or both terminals present.</exception>
    public static (string PortName, SerialDevice Device) Resolve(
        IEnumerable<SerialPortCandidate> candidates, string? portName, SerialDevice device)
    {
        var list = candidates as IReadOnlyList<SerialPortCandidate> ?? candidates.ToList();

        if (device == SerialDevice.Sunmi)
            return (portName ?? SelectSunmiPort(list)
                ?? throw new InvalidOperationException("No Sunmi found on USB. Check the cable, or set the port."), device);

        if (device == SerialDevice.Ingenico)
            return (portName ?? FindIngenicoPort()
                ?? throw new InvalidOperationException("Ingenico Lane/3000 not found. Check the USB connection."), device);

        // Auto, port given: a Sunmi if the system identifies it as one, else an Ingenico.
        if (portName != null)
        {
            var known = list.Any(c => string.Equals(c.PortName, portName, StringComparison.OrdinalIgnoreCase) && IsSunmi(c));
            return (portName, known ? SerialDevice.Sunmi : SerialDevice.Ingenico);
        }

        var ingenico = list.Where(c => c.VendorId == IngenicoVendorId).ToList();
        var sunmi = list.Where(IsSunmi).ToList();
        if (ingenico.Count > 0 && sunmi.Count > 0)
            throw new InvalidOperationException(
                $"Both an Ingenico ({ingenico[0].PortName}) and a Sunmi ({sunmi[0].PortName}) are on USB. " +
                "Set the device (SerialDevice.Ingenico or SerialDevice.Sunmi) and the port.");
        if (sunmi.Count > 0) return (SelectSunmiPort(sunmi)!, SerialDevice.Sunmi);
        if (ingenico.Count > 0) return (ingenico[0].PortName, SerialDevice.Ingenico);

        var fallback = SelectIngenicoPort(list);
        if (fallback != null) return (fallback, SerialDevice.Ingenico);

        var seen = list.Count == 0 ? "none" : string.Join(", ", list.Select(c => c.PortName));
        throw new InvalidOperationException(
            $"No TKpay terminal found on USB (ports seen: {seen}). Check the cable, or set the port and the device.");
    }

    /// <summary>
    /// The serial ports present, each with its USB vendor id and manufacturer when the system
    /// gives them (<c>null</c> otherwise).
    /// <list type="bullet">
    /// <item>Windows: registry entries of USB devices with a COM port, kept only if the port is present.</item>
    /// <item>macOS: ioreg, the USB device above each /dev/cu.* port.</item>
    /// <item>Linux: /sys/class/tty/ttyACM*, vendor id from the USB interface's uevent.</item>
    /// </list>
    /// </summary>
    public static SerialPortCandidate[] ListCandidates()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return ParseIoreg(RunIoreg()).ToArray();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return ListOnWindows();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return ListOnLinux();
        }
        catch { /* enumeration failed: no candidates */ }
        return Array.Empty<SerialPortCandidate>();
    }

    private static string RunIoreg()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("ioreg", "-r -c IOUSBHostDevice -l -w0")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null) return "";
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(3000);
        return output;
    }

    private static readonly Regex IoregNode = new(@"^(?<indent>[ |]*)\+-o .*?<class (?<cls>\w+)", RegexOptions.Compiled);
    private static readonly Regex IoregProp = new(@"""(?<key>[^""]+)"" = (?<value>.*)$", RegexOptions.Compiled);

    /// <summary>
    /// Read ioreg's tree (<c>ioreg -r -c IOUSBHostDevice -l</c>): each <c>IOCalloutDevice</c>
    /// (/dev/cu.*) gets the vendor id and vendor name of the nearest USB device above it.
    /// </summary>
    internal static IReadOnlyList<SerialPortCandidate> ParseIoreg(string output)
    {
        var result = new List<SerialPortCandidate>();
        // Open nodes from the root down: indentation, class, vendor id, vendor name.
        var stack = new List<(int Indent, string Cls, int? Vid, string? Vendor)>();

        foreach (var line in output.Split('\n'))
        {
            var node = IoregNode.Match(line);
            if (node.Success)
            {
                var indent = node.Groups["indent"].Length;
                while (stack.Count > 0 && stack[stack.Count - 1].Indent >= indent) stack.RemoveAt(stack.Count - 1);
                stack.Add((indent, node.Groups["cls"].Value, null, null));
                continue;
            }
            var prop = IoregProp.Match(line);
            if (!prop.Success || stack.Count == 0) continue;

            var top = stack[stack.Count - 1];
            var key = prop.Groups["key"].Value;
            var value = prop.Groups["value"].Value.Trim();
            if (key == "idVendor" && int.TryParse(value, out var vid))
                stack[stack.Count - 1] = (top.Indent, top.Cls, vid, top.Vendor);
            else if (key == "USB Vendor Name")
                stack[stack.Count - 1] = (top.Indent, top.Cls, top.Vid, value.Trim('"'));
            else if (key == "IOCalloutDevice")
            {
                var path = value.Trim('"');
                int? deviceVid = null;
                string? vendor = null;
                for (var i = stack.Count - 1; i >= 0; i--)
                {
                    if (stack[i].Cls is not ("IOUSBHostDevice" or "IOUSBDevice")) continue;
                    deviceVid = stack[i].Vid;
                    vendor = stack[i].Vendor;
                    break;
                }
                if (!result.Any(c => c.PortName == path))
                    result.Add(new SerialPortCandidate(path, deviceVid, vendor));
            }
        }
        return result;
    }

#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    private static SerialPortCandidate[] ListOnWindows()
    {
        var present = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
        var result = new List<SerialPortCandidate>();
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (key == null) return result.ToArray();

        foreach (var vidPid in key.GetSubKeyNames())
        {
            var m = Regex.Match(vidPid, "VID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            int? vid = m.Success ? Convert.ToInt32(m.Groups[1].Value, 16) : null;
            using var vidKey = key.OpenSubKey(vidPid);
            if (vidKey == null) continue;
            foreach (var instance in vidKey.GetSubKeyNames())
            {
                using var devKey = vidKey.OpenSubKey(instance);
                using var paramKey = vidKey.OpenSubKey(instance + @"\Device Parameters");
                if (paramKey?.GetValue("PortName") is not string portName || !present.Contains(portName)) continue;
                // "Mfg" reads like "@oem12.inf,%mfg%;SUNMI": the name follows the last ';'.
                var mfg = devKey?.GetValue("Mfg") as string;
                var manufacturer = mfg == null ? null : mfg.Substring(mfg.LastIndexOf(';') + 1);
                if (!result.Any(c => string.Equals(c.PortName, portName, StringComparison.OrdinalIgnoreCase)))
                    result.Add(new SerialPortCandidate(portName, vid, manufacturer));
            }
        }
        foreach (var port in present)
            if (!result.Any(c => string.Equals(c.PortName, port, StringComparison.OrdinalIgnoreCase)))
                result.Add(new SerialPortCandidate(port, null));
        return result.ToArray();
    }

    private static SerialPortCandidate[] ListOnLinux()
    {
        var result = new List<SerialPortCandidate>();
        foreach (var dir in Directory.GetDirectories("/sys/class/tty/", "ttyACM*"))
        {
            int? vid = null;
            var uevent = Path.Combine(dir, "device", "uevent");
            if (File.Exists(uevent))
            {
                // A USB interface's uevent holds PRODUCT=<vid>/<pid>/<bcd> in hex, e.g. PRODUCT=5c6/901f/318.
                var m = Regex.Match(File.ReadAllText(uevent), @"PRODUCT=([0-9a-fA-F]+)/");
                if (m.Success) vid = Convert.ToInt32(m.Groups[1].Value, 16);
            }
            result.Add(new SerialPortCandidate("/dev/" + Path.GetFileName(dir), vid));
        }
        return result.ToArray();
    }

    private static bool IsCdcAcm(string portName) =>
        portName.Contains("usbmodem", StringComparison.OrdinalIgnoreCase) ||
        portName.Contains("ttyACM", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A discovered serial port with its USB vendor id and manufacturer (each <c>null</c> if
/// unknown), used by <see cref="PortDiscovery.SelectIngenicoPort"/>,
/// <see cref="PortDiscovery.SelectSunmiPort"/> and <see cref="PortDiscovery.Resolve"/>.
/// </summary>
/// <param name="PortName">Device path or COM name (e.g. "/dev/cu.usbmodem1401", "COM3").</param>
/// <param name="VendorId">USB vendor id, or <c>null</c> if it could not be read.</param>
/// <param name="Manufacturer">USB manufacturer name (e.g. "SUNMI"), or <c>null</c> if unknown.</param>
public readonly record struct SerialPortCandidate(string PortName, int? VendorId, string? Manufacturer = null);
