using TKPay.Naps.Connection;
using TKPay.Naps.Models;
using Xunit;

namespace TKPay.Naps.Tests;

public class PortDiscoverySelectionTests
{
    [Fact]
    public void SelectIngenicoPort_PrefersVidMatch()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/cu.usbmodemAAA", 0x1234),
            new SerialPortCandidate("/dev/cu.usbmodemBBB", PortDiscovery.IngenicoVendorId),
            new SerialPortCandidate("/dev/cu.usbserialCCC", 0x0403),
        };

        Assert.Equal("/dev/cu.usbmodemBBB", PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void SelectIngenicoPort_VidMatchWinsOverEarlierCdcAcm()
    {
        // A CDC-ACM device appears first, but the VID match must still be chosen.
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/ttyACM0", null),
            new SerialPortCandidate("COM7", PortDiscovery.IngenicoVendorId),
        };

        Assert.Equal("COM7", PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void SelectIngenicoPort_FallsBackToCdcAcm_UsbModem()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/cu.Bluetooth-Incoming", null),
            new SerialPortCandidate("/dev/cu.usbmodem1401", 0x2222),
        };

        Assert.Equal("/dev/cu.usbmodem1401", PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void SelectIngenicoPort_FallsBackToCdcAcm_TtyAcm()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/ttyUSB0", 0x0403),
            new SerialPortCandidate("/dev/ttyACM0", 0x9999),
        };

        Assert.Equal("/dev/ttyACM0", PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void SelectIngenicoPort_NoMatch_ReturnsNull()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/ttyUSB0", 0x0403),
            new SerialPortCandidate("COM1", null),
        };

        Assert.Null(PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void SelectIngenicoPort_EmptyList_ReturnsNull()
    {
        Assert.Null(PortDiscovery.SelectIngenicoPort(Array.Empty<SerialPortCandidate>()));
    }

    [Fact]
    public void IngenicoVendorId_Is0B00()
    {
        Assert.Equal(0x0B00, PortDiscovery.IngenicoVendorId);
        Assert.Equal(2816, PortDiscovery.IngenicoVendorId);
    }
}

public class TransportProtocolDefaultTests
{
    [Fact]
    public void Serial_DefaultsToV2()
    {
        // The Lane3600 over USB ends every reply with '!'.
        var config = NapsConfig.Serial();
        Assert.Equal(TransportType.UsbSerial, config.Transport);
        Assert.Equal(ProtocolVersion.V2, config.ProtocolVersion);
        Assert.Equal('!', config.Terminator);
    }

    [Fact]
    public void Tcp_DefaultsToV2()
    {
        var config = new NapsConfig("192.168.1.100");
        Assert.Equal(TransportType.TcpSocket, config.Transport);
        Assert.Equal(ProtocolVersion.V2, config.ProtocolVersion);
        Assert.Equal('!', config.Terminator);
    }

    [Fact]
    public void Serial_ExplicitV2_Overrides()
    {
        var config = NapsConfig.Serial(protocolVersion: ProtocolVersion.V2);
        Assert.Equal(ProtocolVersion.V2, config.ProtocolVersion);
        Assert.Equal('!', config.Terminator);
    }

    [Fact]
    public void Tcp_ExplicitV1_Overrides()
    {
        var config = new NapsConfig("192.168.1.100", protocolVersion: ProtocolVersion.V1);
        Assert.Equal(ProtocolVersion.V1, config.ProtocolVersion);
        Assert.Equal('?', config.Terminator);
    }

    [Theory]
    [InlineData(TransportType.UsbSerial, ProtocolVersion.V2)]
    [InlineData(TransportType.TcpSocket, ProtocolVersion.V2)]
    public void ResolveDefaultProtocol_PerTransport(TransportType transport, ProtocolVersion expected)
    {
        Assert.Equal(expected, NapsConfig.ResolveDefaultProtocol(transport));
    }

    [Fact]
    public void Serial_Defaults_PortNameNull_Baud115200()
    {
        var config = NapsConfig.Serial();
        Assert.Null(config.SerialPortName);
        Assert.Equal(115200, config.SerialBaudRate);
    }

    [Fact]
    public void Serial_CustomPortAndBaud_Preserved()
    {
        var config = NapsConfig.Serial("/dev/cu.usbmodem1401", baudRate: 9600);
        Assert.Equal("/dev/cu.usbmodem1401", config.SerialPortName);
        Assert.Equal(9600, config.SerialBaudRate);
    }

    [Fact]
    public void Serial_BlankPortName_NormalizedToNull()
    {
        var config = NapsConfig.Serial("   ");
        Assert.Null(config.SerialPortName);
    }
}

public class SerialReadyWaitTests
{
    private static readonly DateTime Opened = new(2026, 11, 11, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstFrameWaitsUntilPortOpen32Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(32), SerialConnection.RemainingWait(Opened, default, Opened, false));
        Assert.Equal(TimeSpan.FromSeconds(2), SerialConnection.RemainingWait(Opened, default, Opened.AddSeconds(30), false));
    }

    [Fact]
    public void NoWaitOncePortHasBeenOpen32Seconds()
    {
        Assert.Equal(TimeSpan.Zero, SerialConnection.RemainingWait(Opened, default, Opened.AddSeconds(32), false));
        Assert.Equal(TimeSpan.Zero, SerialConnection.RemainingWait(Opened, default, Opened.AddMinutes(10), false));
    }

    [Fact]
    public void ConfirmationWaitsHalfASecondAfterTheLastReply()
    {
        var lastRx = Opened.AddSeconds(50);
        Assert.Equal(TimeSpan.FromMilliseconds(500), SerialConnection.RemainingWait(Opened, lastRx, lastRx, true));
        Assert.Equal(TimeSpan.Zero, SerialConnection.RemainingWait(Opened, lastRx, lastRx.AddSeconds(1), true));
    }

    [Fact]
    public void NewOperationWaitsThreeSecondsAfterTheLastReply()
    {
        // Lane3600: a TM 003 right after TM 102, or a TM 001 0.5 s after TM 109, was lost.
        var lastRx = Opened.AddSeconds(50);
        Assert.Equal(TimeSpan.FromSeconds(3), SerialConnection.RemainingWait(Opened, lastRx, lastRx, false));
        Assert.Equal(TimeSpan.FromSeconds(2), SerialConnection.RemainingWait(Opened, lastRx, lastRx.AddSeconds(1), false));
        Assert.Equal(TimeSpan.Zero, SerialConnection.RemainingWait(Opened, lastRx, lastRx.AddSeconds(3), false));
    }

    [Theory]
    [InlineData("001003002003007", true)]
    [InlineData("001003004003007", true)]
    [InlineData("001003001002003", false)]
    [InlineData("001003003003007", false)]
    [InlineData("001003009003007", false)]
    public void IsPhase2_OnlyForPaymentAndVoidConfirmations(string frame, bool expected) =>
        Assert.Equal(expected, SerialConnection.IsPhase2(frame));
}

public class SunmiUsbDiscoveryTests
{
    private static readonly SerialPortCandidate Lane = new("COM3", PortDiscovery.IngenicoVendorId);
    private static readonly SerialPortCandidate P2 = new("COM4", PortDiscovery.SunmiVendorId, "SUNMI");

    [Fact]
    public void SunmiVendorId_Is05C6() => Assert.Equal(0x05C6, PortDiscovery.SunmiVendorId);

    [Fact]
    public void SelectSunmiPort_PrefersManufacturerOverVendorId()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("COM5", PortDiscovery.SunmiVendorId, "Qualcomm"),
            new SerialPortCandidate("COM6", null, "SUNMI"),
        };
        Assert.Equal("COM6", PortDiscovery.SelectSunmiPort(candidates));
    }

    [Fact]
    public void SelectSunmiPort_NoFallbackToOtherPorts()
    {
        Assert.Null(PortDiscovery.SelectSunmiPort(new[] { Lane, new SerialPortCandidate("/dev/ttyACM0", null) }));
    }

    [Fact]
    public void SelectIngenicoPort_CdcFallbackSkipsSunmi()
    {
        var candidates = new[]
        {
            new SerialPortCandidate("/dev/cu.usbmodem1201", PortDiscovery.SunmiVendorId, "SUNMI"),
            new SerialPortCandidate("/dev/cu.usbmodem1401", null),
        };
        Assert.Equal("/dev/cu.usbmodem1401", PortDiscovery.SelectIngenicoPort(candidates));
    }

    [Fact]
    public void Auto_OnlySunmi_PicksSunmi()
    {
        Assert.Equal(("COM4", SerialDevice.Sunmi), PortDiscovery.Resolve(new[] { P2 }, null, SerialDevice.Auto));
    }

    [Fact]
    public void Auto_OnlyLane_PicksIngenico()
    {
        Assert.Equal(("COM3", SerialDevice.Ingenico), PortDiscovery.Resolve(new[] { Lane }, null, SerialDevice.Auto));
    }

    [Fact]
    public void Auto_BothTerminals_FailsNamingBoth()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => PortDiscovery.Resolve(new[] { Lane, P2 }, null, SerialDevice.Auto));
        Assert.Contains("COM3", ex.Message);
        Assert.Contains("COM4", ex.Message);
    }

    [Fact]
    public void Auto_UnidentifiedCdcPort_IsIngenico()
    {
        Assert.Equal(("/dev/ttyACM0", SerialDevice.Ingenico),
            PortDiscovery.Resolve(new[] { new SerialPortCandidate("/dev/ttyACM0", null) }, null, SerialDevice.Auto));
    }

    [Fact]
    public void Auto_NothingFound_FailsListingPorts()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => PortDiscovery.Resolve(new[] { new SerialPortCandidate("COM1", null) }, null, SerialDevice.Auto));
        Assert.Contains("COM1", ex.Message);
    }

    [Fact]
    public void Auto_ExplicitPort_IdentifiedAsSunmi()
    {
        Assert.Equal(("com4", SerialDevice.Sunmi), PortDiscovery.Resolve(new[] { Lane, P2 }, "com4", SerialDevice.Auto));
    }

    [Fact]
    public void Auto_ExplicitPort_NotIdentified_IsIngenico()
    {
        Assert.Equal(("COM9", SerialDevice.Ingenico), PortDiscovery.Resolve(new[] { P2 }, "COM9", SerialDevice.Auto));
    }

    [Fact]
    public void ExplicitSunmi_KeepsDeviceAndPort()
    {
        Assert.Equal(("COM7", SerialDevice.Sunmi), PortDiscovery.Resolve(new[] { Lane }, "COM7", SerialDevice.Sunmi));
        Assert.Equal(("COM4", SerialDevice.Sunmi), PortDiscovery.Resolve(new[] { Lane, P2 }, null, SerialDevice.Sunmi));
    }

    [Fact]
    public void ExplicitSunmi_NotFound_Fails()
    {
        Assert.Throws<InvalidOperationException>(() => PortDiscovery.Resolve(new[] { Lane }, null, SerialDevice.Sunmi));
    }

    [Fact]
    public void ParseIoreg_TakesVendorOfTheUsbDeviceAboveThePort()
    {
        // Shape of `ioreg -r -c IOUSBHostDevice -l -w0`: interfaces repeat idVendor, the callout
        // device sits several levels below the USB device.
        const string ioreg = """
+-o SUNMI P2@01100000  <class IOUSBHostDevice, id 0x100001234, registered, matched, active, busy 0 (5 ms), retain 30>
  | {
  |   "idProduct" = 36895
  |   "USB Vendor Name" = "SUNMI"
  |   "idVendor" = 1478
  | }
  | 
  +-o IOUSBHostInterface@0  <class IOUSBHostInterface, id 0x100001235, registered, matched, active, busy 0 (1 ms), retain 8>
  | | {
  | |   "idVendor" = 1478
  | | }
  | | 
  | +-o AppleUSBACMControl  <class AppleUSBACMControl, id 0x100001236, !registered, !matched, active, busy 0, retain 5>
  +-o IOUSBHostInterface@1  <class IOUSBHostInterface, id 0x100001237, registered, matched, active, busy 0 (1 ms), retain 8>
    +-o AppleUSBACMData  <class AppleUSBACMData, id 0x100001238, registered, matched, active, busy 0 (0 ms), retain 7>
      +-o IOSerialBSDClient  <class IOSerialBSDClient, id 0x100001239, registered, matched, active, busy 0 (0 ms), retain 5>
          {
            "IOCalloutDevice" = "/dev/cu.usbmodem1201"
            "IODialinDevice" = "/dev/tty.usbmodem1201"
          }
          
+-o Lane/3000@01200000  <class IOUSBHostDevice, id 0x100002234, registered, matched, active, busy 0 (5 ms), retain 30>
  | {
  |   "USB Vendor Name" = "INGENICO"
  |   "idVendor" = 2816
  | }
  | 
  +-o IOUSBHostInterface@1  <class IOUSBHostInterface, id 0x100002237, registered, matched, active, busy 0 (1 ms), retain 8>
    +-o AppleUSBACMData  <class AppleUSBACMData, id 0x100002238, registered, matched, active, busy 0 (0 ms), retain 7>
      +-o IOSerialBSDClient  <class IOSerialBSDClient, id 0x100002239, registered, matched, active, busy 0 (0 ms), retain 5>
          {
            "IOCalloutDevice" = "/dev/cu.usbmodem1401"
          }
""";
        var ports = PortDiscovery.ParseIoreg(ioreg);
        Assert.Equal(
            new[]
            {
                new SerialPortCandidate("/dev/cu.usbmodem1201", 0x05C6, "SUNMI"),
                new SerialPortCandidate("/dev/cu.usbmodem1401", 0x0B00, "INGENICO"),
            },
            ports);
    }

    [Fact]
    public void Serial_DefaultsToAuto()
    {
        Assert.Equal(SerialDevice.Auto, NapsConfig.Serial().SerialDevice);
        Assert.Equal(SerialDevice.Sunmi, NapsConfig.Serial("COM4", device: SerialDevice.Sunmi).SerialDevice);
    }

    [Fact]
    public async Task NetworkTest_Sunmi_SendsNothing()
    {
        // No port COM404 exists: a frame sent would fail to connect, not return UNSUPPORTED.
        await using var client = new NapsPayClient(NapsConfig.Serial("COM404", device: SerialDevice.Sunmi));
        var result = await client.NetworkTestAsync();
        Assert.Equal("UNSUPPORTED", result.ResponseCode);
    }
}
