using System.Net;
using System.Net.Sockets;
using System.Text;
using TKPay.Naps;
using TKPay.Naps.Models;
using TKPay.Naps.Protocol;
using Xunit;

namespace TKPay.Naps.Tests;

/// <summary>
/// NapsPay v5.4.4 flow tests against an in-process fake terminal: the two-phase
/// void (TM 003 → 103, TM 004 → 104) and refusal of the payment confirmation (TM 102).
/// </summary>
public class NapsPay544FlowTests
{
    private static string F(string tag, string value) => TlvProtocol.BuildField(tag, value);

    private const string Receipt = "03000201031001S0320001C033005HELLO";

    /// <summary>
    /// Accept one connection; for each request frame received, reply with
    /// <paramref name="reply"/>(frame) + '!' (or stay silent when it returns null).
    /// Returns the port and a task yielding every request frame received.
    /// </summary>
    internal static (int port, Task<List<string>> requests) StartTerminal(Func<string, string?> reply)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var task = Task.Run(async () =>
        {
            var frames = new List<string>();
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[4096];
            try
            {
                while (true)
                {
                    var n = await stream.ReadAsync(buf, 0, buf.Length);
                    if (n == 0) break;
                    var frame = Encoding.UTF8.GetString(buf, 0, n);
                    frames.Add(frame);
                    var resp = reply(frame);
                    if (resp == null) continue;
                    var bytes = Encoding.UTF8.GetBytes(resp + "!");
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                }
            }
            catch (IOException) { }
            finally { listener.Stop(); }
            return frames;
        });

        return (port, task);
    }

    internal static NapsPayClient Client(int port, TimeSpan? confirmationTimeout = null) =>
        new(new NapsConfig("127.0.0.1", port,
            timeout: TimeSpan.FromSeconds(5),
            confirmationTimeout: confirmationTimeout ?? TimeSpan.FromSeconds(5)));

    // -------------------------------------------------------------------------
    // Request building
    // -------------------------------------------------------------------------

    [Fact]
    public void CancellationConfirmationRequest_UsesTm004_SequenceInNsNotNsa()
    {
        var fields = TlvProtocol.Parse(
            TlvProtocol.BuildCancellationConfirmationRequest("123456", "0100001", "000042", "000000015000"));

        Assert.Equal("004", fields[TlvTags.Tm]);
        Assert.Equal("000000015000", fields[TlvTags.Mt]);   // echoed verbatim from TM 103
        Assert.Equal("123456", fields[TlvTags.Stan]);
        Assert.Equal("0100001", fields[TlvTags.Ncai]);
        Assert.Equal("000042", fields[TlvTags.Ns]);         // spec §4.4: 004.NS = 003 NS
        Assert.False(fields.ContainsKey(TlvTags.Nsa));
        Assert.True(fields.ContainsKey(TlvTags.Da));
        Assert.True(fields.ContainsKey(TlvTags.He));
    }

    [Fact]
    public void CancellationConfirmationRequest_SpecFieldOrder_EchoesTm103()
    {
        var tlv = TlvProtocol.BuildCancellationConfirmationRequest(
            "123456", "0100001", "000042", "000000015000", "504", "06112026", "101500");

        // Spec v2 §4.4 order, accepted by the Ingenico Lane3600 (TM 104 CR 000).
        Assert.StartsWith(
            F("001", "004") + F("003", "0100001") + F("004", "000042") + F("008", "123456")
            + F("002", "000000015000") + F("012", "504") + F("018", "06112026") + F("019", "101500") + "014008",
            tlv);
    }

    [Fact]
    public void CancellationRequest_CarriesNewNs_AndPaymentSequenceInNsa()
    {
        var tlv = TlvProtocol.BuildCancellationRequest("123456", "0100001", "000099", 15000, "000042");
        var fields = TlvProtocol.Parse(tlv);

        Assert.Equal("003", fields[TlvTags.Tm]);
        Assert.Equal("000099", fields[TlvTags.Ns]);    // spec §4.3: NS is mandatory; without it the Lane3600 answers CR 307
        Assert.Equal("000042", fields[TlvTags.Nsa]);
        Assert.Equal("15000", fields[TlvTags.Mt]);
        Assert.Equal("123456", fields[TlvTags.Stan]);
        Assert.StartsWith(F("001", "003") + F("003", "0100001") + F("004", "000099") + "014008", tlv);
    }

    [Theory]
    [InlineData("302", "Record not found on file")]
    [InlineData("482", "Transaction already cancelled")]
    [InlineData("902", "Invalid transaction")]
    [InlineData("265", "Please use the chip")]
    [InlineData("481", "Reversal amount incorrect")]
    public void ResponseCodes_CoverNapsPayIsoTable(string code, string expected)
    {
        Assert.Equal(expected, TlvProtocol.DescribeResponse(code));
    }

    [Fact]
    public async Task NetworkTestAsync_OverTcp_SendsNothing_ReturnsUnsupported()
    {
        // Sunmi NapsPay answers TM 009 with TM 101 / CR 902; a test frame crashed the app.
        var (port, requests) = StartTerminal(_ => F("001", "109") + F("013", "000"));

        var result = await Client(port).NetworkTestAsync();

        Assert.False(result.Success);
        Assert.Equal("UNSUPPORTED", result.ResponseCode);
        using (var c = new System.Net.Sockets.TcpClient()) c.Connect("127.0.0.1", port); // release the fake terminal
        Assert.Empty(await requests);
    }

    [Fact]
    public async Task SettlementAsync_SendsNothing_ReturnsUnsupported()
    {
        // TM 010 is the totals ticket (spec v2.0 §4.7); the protocol has no telecollecte message.
        var (port, requests) = StartTerminal(_ => F("001", "110") + F("013", "000"));

#pragma warning disable CS0618
        var result = await Client(port).SettlementAsync("01", "00001");
#pragma warning restore CS0618

        Assert.False(result.Success);
        Assert.Equal("UNSUPPORTED", result.ResponseCode);
        Assert.Equal("Telecollecte is not part of the NapsPay ECR protocol: run it from the terminal menu. "
                     + "Use TotalsAsync() for the daily totals ticket.", result.Error);
        using (var c = new System.Net.Sockets.TcpClient()) c.Connect("127.0.0.1", port); // release the fake terminal
        Assert.Empty(await requests);
    }

    // -------------------------------------------------------------------------
    // Two-phase void
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CancelAsync_Tm104ReceiptIsMerchantCopy_WhenTm103HasNone()
    {
        // Ingenico Lane3600: TM 103 carries no DP; TM 104 carries the only void receipt.
        var (port, requests) = StartTerminal(frame =>
        {
            var tm = TlvProtocol.Parse(frame)[TlvTags.Tm];
            return tm switch
            {
                "003" => F("001", "103") + F("003", "0100001") + F("013", "000") + F("008", "123456")
                       + F("002", "000000015000") + F("012", "504")
                       + F("018", "06112026") + F("019", "101500"),
                "004" => F("001", "104") + F("003", "0100001") + F("013", "000")
                       + F("008", "000777") + F("010", Receipt),
                _ => null
            };
        });

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);
        await requests;

        Assert.True(result.IsSuccess);
        Assert.Equal("000777", result.Stan);
        Assert.NotNull(result.MerchantReceipt);
        Assert.Null(result.CustomerReceipt);
    }

    [Fact]
    public async Task CancelAsync_Sends004After103_AndReturnsVoidStanAndReceipts()
    {
        var (port, requests) = StartTerminal(frame =>
        {
            var tm = TlvProtocol.Parse(frame)[TlvTags.Tm];
            return tm switch
            {
                "003" => F("001", "103") + F("003", "0100001") + F("013", "000") + F("008", "123456")
                       + F("002", "000000015000") + F("012", "504")
                       + F("018", "06112026") + F("019", "101500") + F("010", Receipt),
                "004" => F("001", "104") + F("003", "0100001") + F("013", "000")
                       + F("008", "000777") + F("010", Receipt),
                _ => null
            };
        });

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);
        var frames = await requests;

        Assert.True(result.IsSuccess);
        Assert.Equal(CancellationStatus.Completed, result.Status);
        Assert.Equal("000", result.ResponseCode);
        Assert.Equal("000777", result.Stan);           // void STAN from TM 104
        Assert.NotNull(result.MerchantReceipt);
        Assert.NotNull(result.CustomerReceipt);

        Assert.Equal(2, frames.Count);                 // both phases on one connection
        var find = TlvProtocol.Parse(frames[0]);
        Assert.Equal("003", find[TlvTags.Tm]);
        Assert.Equal("000042", find[TlvTags.Nsa]);         // the payment's sequence
        var confirm = TlvProtocol.Parse(frames[1]);
        Assert.Equal("004", confirm[TlvTags.Tm]);
        Assert.Equal("123456", confirm[TlvTags.Stan]);
        Assert.Equal("000000015000", confirm[TlvTags.Mt]);  // echoed from TM 103
        Assert.Equal("504", confirm[TlvTags.DE]);
        Assert.Equal("06112026", confirm[TlvTags.Datr]);
        Assert.Equal("101500", confirm[TlvTags.Hetr]);
        Assert.Equal(find[TlvTags.Ns], confirm[TlvTags.Ns]); // spec §4.4: 004.NS = 003.NS
        Assert.False(confirm.ContainsKey(TlvTags.Nsa));
    }

    [Fact]
    public async Task CancelAsync_103WithoutMt_FallsBackToRequestAmount()
    {
        var (port, requests) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "003"
                ? F("001", "103") + F("013", "000") + F("008", "123456")
                : F("001", "104") + F("013", "000") + F("008", "000777"));

        await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);
        var frames = await requests;

        Assert.Equal("15000", TlvProtocol.Parse(frames[1])[TlvTags.Mt]);
    }

    [Fact]
    public async Task CancelAsync_104Cr480_IsCompleted()
    {
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "003"
                ? F("001", "103") + F("013", "000") + F("008", "123456")
                : F("001", "104") + F("013", "480") + F("008", "000777"));

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);

        Assert.True(result.IsSuccess);
        Assert.Equal(CancellationStatus.Completed, result.Status);
        Assert.Equal("480", result.ResponseCode);
        Assert.Equal("000777", result.Stan);
    }

    [Fact]
    public async Task CancelAsync_104Cr995_IsPending_KeepsStanAndMerchantReceipt()
    {
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "003"
                ? F("001", "103") + F("013", "000") + F("008", "123456") + F("010", Receipt)
                : F("001", "104") + F("013", "995"));

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);

        Assert.False(result.IsSuccess);
        Assert.True(result.IsPending);
        Assert.Equal(CancellationStatus.Pending, result.Status);
        Assert.Equal("995", result.ResponseCode);
        Assert.Equal("123456", result.Stan);
        Assert.NotNull(result.MerchantReceipt);
        Assert.Null(result.CustomerReceipt);
    }

    [Fact]
    public async Task CancelAsync_Declined103_DoesNotSend004()
    {
        var (port, requests) = StartTerminal(_ =>
            F("001", "103") + F("003", "0100001") + F("013", "302"));

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);
        var frames = await requests;

        Assert.False(result.IsSuccess);
        Assert.Equal(CancellationStatus.Failed, result.Status);
        Assert.Equal("302", result.ResponseCode);
        Assert.Single(frames);
    }

    [Theory]
    [InlineData("302")]
    [InlineData("992")]   // live v5.4.4: already cancelled / not cancellable
    [InlineData("909")]   // live v5.4.4: TM 004 refused (e.g. without MT)
    public async Task CancelAsync_Refused104_IsFailure(string code)
    {
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "003"
                ? F("001", "103") + F("013", "000")
                : F("001", "104") + F("013", code));

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsPending);
        Assert.Equal(CancellationStatus.Failed, result.Status);
        Assert.Equal(code, result.ResponseCode);
    }

    [Fact]
    public async Task CancelAsync_No104Reply_FailsClosedAsPending()
    {
        // TM 103 CR=000 only means "found"; TM 004 executes the reversal (spec §4.4).
        // No TM 104 reply → outcome unknown → pending, never a completed void.
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "003"
                ? F("001", "103") + F("013", "000") + F("008", "123456") + F("010", Receipt)
                : null);

        var result = await Client(port, TimeSpan.FromMilliseconds(500))
            .CancelAsync("123456", "01", "00001", "000042", 15000);

        Assert.False(result.IsSuccess);
        Assert.True(result.IsPending);
        Assert.Equal(CancellationStatus.Pending, result.Status);
        Assert.Equal("", result.ResponseCode);
        Assert.Equal("123456", result.Stan);           // for TM 008 verification
        Assert.NotNull(result.MerchantReceipt);
        Assert.Null(result.CustomerReceipt);
    }

    [Fact]
    public async Task CancelAsync_Direct104_IsAcceptedWithoutConfirmation()
    {
        var (port, requests) = StartTerminal(_ =>
            F("001", "104") + F("013", "000") + F("008", "000777"));

        var result = await Client(port).CancelAsync("123456", "01", "00001", "000042", 15000);
        var frames = await requests;

        Assert.True(result.IsSuccess);
        Assert.Single(frames);
    }

    // -------------------------------------------------------------------------
    // Payment confirmation refusal (TM 102)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("482")]
    [InlineData("302")]
    public async Task ProcessPaymentAsync_Refused102_IsNotApproved(string code)
    {
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "001"
                ? F("001", "101") + F("004", "000001") + F("013", "000") + F("008", "123456")
                : F("001", "102") + F("013", code));

        var result = await Client(port).ProcessPaymentAsync(
            new PaymentRequest(amount: 150.00m, registerId: "01", cashierId: "00001"));

        Assert.False(result.IsApproved());
        Assert.False(result.Success);
        Assert.Equal(code, result.ResponseCode);
    }

    [Fact]
    public async Task ProcessPaymentAsync_Approved102_IsApproved()
    {
        var (port, _) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "001"
                ? F("001", "101") + F("004", "000001") + F("013", "000") + F("008", "123456")
                : F("001", "102") + F("013", "000") + F("008", "123456"));

        var result = await Client(port).ProcessPaymentAsync(
            new PaymentRequest(amount: 150.00m, registerId: "01", cashierId: "00001"));

        Assert.True(result.IsApproved());
        Assert.Equal("123456", result.Stan);
    }

    [Fact]
    public async Task ProcessPaymentAsync_Lost102_IsDeclinedWithStanAndMerchantCopy()
    {
        // TM 101 approved, then the terminal never answers TM 002.
        var (port, requests) = StartTerminal(frame =>
            TlvProtocol.Parse(frame)[TlvTags.Tm] == "001"
                ? F("001", "101") + F("004", "000001") + F("013", "000") + F("008", "123456")
                  + F("007", "516794******3315") + F("010", Receipt)
                : null);

        var result = await Client(port, confirmationTimeout: TimeSpan.FromSeconds(1)).ProcessPaymentAsync(
            new PaymentRequest(amount: 150.00m, registerId: "01", cashierId: "00001"));

        Assert.False(result.IsApproved());
        Assert.False(result.Success);
        Assert.Equal("TIMEOUT", result.ResponseCode);
        Assert.Equal("123456", result.Stan);
        Assert.Equal("516794******3315", result.MaskedCardNumber);
        Assert.NotNull(result.MerchantReceipt);
        Assert.Null(result.CustomerReceipt);
        Assert.Contains("last ticket", result.Error);
        Assert.Equal(2, (await requests).Count); // TM 001 and TM 002 were sent
    }

    [Fact]
    public async Task ProcessPaymentAsync_ConnectionClosedAfter002_IsDeclinedWithStan()
    {
        // TM 101 approved; the terminal closes the connection on TM 002 instead of answering.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var terminal = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[4096];
            await stream.ReadAsync(buf, 0, buf.Length); // TM 001
            var tm101 = Encoding.UTF8.GetBytes(
                F("001", "101") + F("004", "000001") + F("013", "000") + F("008", "123456") + "!");
            await stream.WriteAsync(tm101, 0, tm101.Length);
            await stream.ReadAsync(buf, 0, buf.Length); // TM 002, then close without a reply
            listener.Stop();
        });

        var result = await Client(port).ProcessPaymentAsync(
            new PaymentRequest(amount: 150.00m, registerId: "01", cashierId: "00001"));
        await terminal;

        Assert.False(result.IsApproved());
        Assert.Equal("TIMEOUT", result.ResponseCode);
        Assert.Equal("123456", result.Stan);
        Assert.Contains("last ticket", result.Error);
    }

    [Fact]
    public async Task ProcessPaymentAsync_ApprovedWithoutStan_IsDeclined_NothingConfirmed()
    {
        var (port, requests) = StartTerminal(_ => F("001", "101") + F("004", "000001") + F("013", "000"));

        var result = await Client(port).ProcessPaymentAsync(
            new PaymentRequest(amount: 150.00m, registerId: "01", cashierId: "00001"));

        Assert.False(result.Success);
        Assert.Equal("INVALID_RESPONSE", result.ResponseCode);
        var frames = await requests;
        Assert.Single(frames); // no TM 002
    }

    // -------------------------------------------------------------------------
    // Duplicate receipt by STAN (TM 008)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DuplicateReceiptByStanAsync_SendsStan_AndReturnsReceipt()
    {
        var (port, requests) = StartTerminal(_ =>
            F("001", "108") + F("013", "000") + F("008", "124589") + F("010", Receipt));

        var result = await Client(port).DuplicateReceiptByStanAsync("124589");
        var frames = await requests;

        Assert.True(result.IsApproved());
        Assert.Equal("124589", result.Stan);
        Assert.NotNull(result.MerchantReceipt);
        var req = TlvProtocol.Parse(frames[0]);
        Assert.Equal("008", req[TlvTags.Tm]);
        Assert.Equal("124589", req[TlvTags.Stan]);
    }
}
