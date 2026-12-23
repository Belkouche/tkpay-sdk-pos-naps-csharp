namespace TKPay.Naps.Models;

/// <summary>
/// Terminal behind the USB serial port. It sets how requests are framed: a '!' ends every
/// request to an Ingenico, and may crash the payment app of a Sunmi.
/// </summary>
public enum SerialDevice
{
    /// <summary>
    /// Default. Chosen from the USB ports when the client connects: USB vendor id 0x0B00 is an
    /// Ingenico; manufacturer "SUNMI" or vendor id 0x05C6 is a Sunmi. With both present it fails
    /// and asks for the device. A port given explicitly that is not identified as a Sunmi is
    /// driven as an Ingenico.
    /// </summary>
    Auto,

    /// <summary>Ingenico Lane3600: requests end with the protocol terminator, lengths count bytes.</summary>
    Ingenico,

    /// <summary>
    /// Sunmi P2 over USB, framed as over TCP: no terminator on requests, text read as UTF-8, and
    /// no network test (TM 009).
    /// </summary>
    Sunmi
}
