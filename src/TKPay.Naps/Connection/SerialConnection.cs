using System.IO.Ports;
using System.Text;
using TKPay.Naps.Models;
using TKPay.Naps.Protocol;

namespace TKPay.Naps.Connection;

/// <summary>
/// USB serial connection to an Ingenico Lane/3000 (CDC-ACM), or to a Sunmi P2 over USB.
///
/// Speaks the same NAPS ASCII TLV protocol as the TCP transport. To an Ingenico each request
/// ends with the resolved terminator ('!' v2, '?' v1) and reply lengths count bytes; to a Sunmi
/// requests are framed as over TCP, with no terminator (a '!' may crash its payment app), and
/// replies are UTF-8 text with lengths in characters. The response is read until a terminator
/// or 1 second of silence.
/// </summary>
internal sealed class SerialConnection : ITerminalConnection
{
    /// <summary>
    /// The Ingenico Lane3600 holds back every answer until ~30 s after the port opens: the
    /// first frame's reply always landed at 30.1 s. A TM 101 delayed that way reached us after
    /// the terminal had given up waiting for TM 002 ("attente validation caisse" timeout), so
    /// the payment was never recorded. Frames sent once the port has been open this long answer
    /// normally, so the first frame waits for it. Keep the client connected between
    /// transactions to pay this once.
    /// </summary>
    internal static readonly TimeSpan ReadyDelay = TimeSpan.FromSeconds(32);

    /// <summary>
    /// Quiet time before a phase-2 frame (TM 002, TM 004), which the terminal is actively
    /// waiting for after its TM 101 / TM 103.
    /// </summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Quiet time before any frame that starts a new operation. After a reply the Lane3600 keeps
    /// showing or printing the result for a moment, and a request arriving then is lost: a TM 003
    /// sent right after TM 102 got no reply, and a TM 001 sent 0.5 s after TM 109 was refused
    /// with CR 100 without asking for a card. The same requests sent 3 s later completed.
    /// </summary>
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);

    private readonly NapsConfig _config;
    private SerialPort? _port;
    private DateTime _openedAtUtc;
    private DateTime _lastRxUtc;

    internal SerialConnection(NapsConfig config)
    {
        _config = config;
        Device = config.SerialDevice;
    }

    /// <summary>True while the serial port is open.</summary>
    public bool IsConnected => _port?.IsOpen == true;

    /// <summary>
    /// Terminal on the port: the configured one, or after <see cref="ConnectAsync"/> the one
    /// identified when the config says <see cref="SerialDevice.Auto"/>.
    /// </summary>
    internal SerialDevice Device { get; private set; }

    /// <summary>Open the serial port, finding the port and the terminal if they are not configured.</summary>
    public Task ConnectAsync(CancellationToken ct = default)
    {
        DisposePort();

        string portName;
        try
        {
            var candidates = _config.SerialDevice == SerialDevice.Ingenico
                ? Array.Empty<SerialPortCandidate>() // Ingenico: the port scan of earlier versions
                : PortDiscovery.ListCandidates();
            (portName, Device) = PortDiscovery.Resolve(candidates, _config.SerialPortName, _config.SerialDevice);
        }
        catch (InvalidOperationException ex)
        {
            throw NapsException.ConnectionFailed(ex);
        }

        try
        {
            _port = new SerialPort(portName, _config.SerialBaudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 50,
                WriteTimeout = (int)_config.Timeout.TotalMilliseconds,
                Handshake = Handshake.None,
                DtrEnable = false,
                RtsEnable = false
            };
            _port.Open();
            _openedAtUtc = DateTime.UtcNow;
        }
        catch (Exception ex) when (ex is not NapsException)
        {
            DisposePort();
            throw NapsException.ConnectionFailed(ex);
        }

        return Task.CompletedTask;
    }

    /// <summary>Close the serial port and release resources.</summary>
    public Task DisconnectAsync()
    {
        DisposePort();
        return Task.CompletedTask;
    }

    /// <summary>Write the TLV message and read the response until the terminator (or silence).</summary>
    public async Task<string> SendAndReceiveAsync(
        string tlvMessage,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (_port is not { IsOpen: true })
            throw NapsException.ConnectionFailed(new InvalidOperationException("Not connected."));

        try
        {
            var wait = RemainingWait(_openedAtUtc, _lastRxUtc, DateTime.UtcNow, IsPhase2(tlvMessage));
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

            // --- Send TLV + terminator. The Lane3600 dropped an unterminated TM 003 sent while
            // it was still finishing a sale (no reply, void timed out); terminated frames, as
            // the Node SDK sends, are taken in that state too. A Sunmi gets none: a '!' may
            // crash its payment app. ---
            var sunmi = Device == SerialDevice.Sunmi;
            var frame = sunmi || tlvMessage.EndsWith(_config.Terminator.ToString())
                ? tlvMessage
                : tlvMessage + _config.Terminator;
            var bytes = Encoding.UTF8.GetBytes(frame);
            _port.DiscardInBuffer();
#if NET5_0_OR_GREATER
            await _port.BaseStream.WriteAsync(bytes, ct);
#else
            await _port.BaseStream.WriteAsync(bytes, 0, bytes.Length, ct);
#endif
            await _port.BaseStream.FlushAsync(ct);

            // --- Receive ---
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            var response = await ReadResponseAsync(_port.BaseStream, byteLengths: !sunmi, cts.Token, ct);
            _lastRxUtc = DateTime.UtcNow;
            return response;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw NapsException.Timeout(ex);
        }
        catch (Exception ex) when (ex is not NapsException)
        {
            throw NapsException.ConnectionFailed(ex);
        }
    }

    /// <summary>
    /// Time to wait before writing: until the port has been open <see cref="ReadyDelay"/>, and
    /// <see cref="SettleDelay"/> (phase 2) or <see cref="IdleDelay"/> (new operation) has
    /// passed since the terminal's last reply.
    /// </summary>
    internal static TimeSpan RemainingWait(DateTime openedAtUtc, DateTime lastRxUtc, DateTime nowUtc, bool phase2)
    {
        var readyAt = openedAtUtc + ReadyDelay;
        var settledAt = lastRxUtc + (phase2 ? SettleDelay : IdleDelay);
        var left = (readyAt > settledAt ? readyAt : settledAt) - nowUtc;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>TM 002 / TM 004: the confirmation the terminal is waiting for, not a new operation.</summary>
    internal static bool IsPhase2(string tlvMessage) =>
        tlvMessage.StartsWith("001003002") || tlvMessage.StartsWith("001003004");

    /// <summary>
    /// Read from the serial stream until an end-of-message terminator ('!' or '?',
    /// both accepted regardless of the configured version), or until 1 second of
    /// silence after the first chunk (fallback for partial frames). Response is
    /// UTF-8; returned with lengths in chars. <paramref name="byteLengths"/>: the reply's lengths
    /// count bytes (Lane3600) and are rewritten; a Sunmi's already count characters.
    /// </summary>
    private static async Task<string> ReadResponseAsync(
        Stream stream, bool byteLengths, CancellationToken outerCt, CancellationToken userCt)
    {

        const int bufSize = 4096;
        var rawBytes = new List<byte>(bufSize);
        var buf = new byte[bufSize];

        // First read — block until data arrives (outer timeout via outerCt).
#if NET5_0_OR_GREATER
        var count = await stream.ReadAsync(buf, outerCt);
#else
        var count = await stream.ReadAsync(buf, 0, buf.Length, outerCt);
#endif
        if (count == 0)
            throw NapsException.InvalidResponse("Connection closed before response.");

        rawBytes.AddRange(buf.Take(count));
        var done = TlvProtocol.IsCompleteResponse(rawBytes, byteLengths);

        // Drain remaining chunks with a 1-second inter-chunk silence fallback.
        while (!done)
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            drainCts.CancelAfter(TimeSpan.FromSeconds(1));

            try
            {
#if NET5_0_OR_GREATER
                count = await stream.ReadAsync(buf, drainCts.Token);
#else
                count = await stream.ReadAsync(buf, 0, buf.Length, drainCts.Token);
#endif
                if (count == 0) break;
                rawBytes.AddRange(buf.Take(count));
                done = TlvProtocol.IsCompleteResponse(rawBytes, byteLengths);
            }
            catch (OperationCanceledException) when (!userCt.IsCancellationRequested)
            {
                break; // 1-second silence — treat as end-of-message
            }
        }

        if (rawBytes.Count == 0)
            throw NapsException.InvalidResponse("Empty response from terminal.");

        // The Lane3600's lengths count bytes: read byte for byte, then rewrite them in characters.
        // A Sunmi's count characters, as over TCP.
        var result = byteLengths
            ? TlvProtocol.ByteLengthsToCharLengths(TlvProtocol.Latin1.GetString(rawBytes.ToArray()))
            : Encoding.UTF8.GetString(rawBytes.ToArray());

        // The terminator ('!' v2, '?' v1), when present, is left in place: TlvProtocol.Parse
        // stops at it on a field boundary. Stripping by character could cut a frame sent
        // without one (TM 103/104) whose receipt text contains or ends with '!' or '?'.
        return result;
    }

    public ValueTask DisposeAsync()
    {
        DisposePort();
        return default;
    }

    private void DisposePort()
    {
        if (_port is null) return;
        try { if (_port.IsOpen) _port.Close(); } catch { /* port may already be dead */ }
        try { _port.Dispose(); } catch { /* ignore */ }
        _port = null;
    }
}
