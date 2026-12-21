using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using ProvodkaNG.Core;
using ProvodkaNG.Core.Depth;
using ProvodkaNG.Core.Devices.DrillerPanel;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;
using ProvodkaNG.Core.Protocols.Wits;
using ProvodkaNG.Core.Transport;
using ProvodkaNG.Core.Witsml;
using ProvodkaNG.Desktop.ViewModels;
using Xunit;

namespace ProvodkaNG.Tests;

public sealed class RigGatewayDrillerPanelTests : IDisposable
{
    [Theory]
    [InlineData(255, 63)]
    [InlineData(254, 62)]
    public void Wits_BatErrorsAreNotExportedAsMeasurements(int battery, int vibration)
    {
        var frame = CreateTestFrame(DspFrameFormat.GeomashRetr) with
        { BatteryPct = battery, VibrZts = vibration };
        var depths = new SensorDepths(DepthSourceKind.Manual, 10, 10, 0, 0, 0, DateTimeOffset.UtcNow);
        var packet = WitsCodec.BuildTelemetryFramePacket(frame, depths, WitsMappingProfile.CreateDefault());
        Assert.DoesNotContain("\r\n0812", packet);
        Assert.DoesNotContain("\r\n0814", packet);
        Assert.Contains("\r\n0813", packet);
    }

    private readonly string _tempRoot;

    public RigGatewayDrillerPanelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ProvodkaNG_Phase3Tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore cleanup lock on Windows
        }
    }

    [Fact]
    public void WitsLegacyProfile_MigratesOnlyOldPairOnce()
    {
        string path = Path.Combine(_tempRoot, "old.json");
        var profile = WitsMappingProfile.CreateDefault();
        profile.MappingVersion = 0;
        profile.LengthUnit = WitsLengthUnit.Feet;
        profile.FindByInternalKey("BitMd")!.WitsCode = "0110";
        profile.FindByInternalKey("BottomHoleMd")!.WitsCode = "0108";
        profile.FindByInternalKey("GkZts")!.WitsCode = "0888";
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(profile));
        var migrated = WitsMappingProfile.LoadOrCreate(path);
        Assert.Equal("0108", migrated.FindByInternalKey("BitMd")!.WitsCode);
        Assert.Equal("0110", migrated.FindByInternalKey("BottomHoleMd")!.WitsCode);
        Assert.Equal("0888", migrated.FindByInternalKey("GkZts")!.WitsCode);
        Assert.Equal(WitsLengthUnit.Feet, migrated.LengthUnit);
        profile.Save(path);
        Assert.Equal("0110", WitsMappingProfile.LoadOrCreate(path).FindByInternalKey("BitMd")!.WitsCode);
        profile.MappingVersion = 0;
        profile.FindByInternalKey("BitMd")!.WitsCode = "0199";
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(profile));
        Assert.Equal("0199", WitsMappingProfile.LoadOrCreate(path).FindByInternalKey("BitMd")!.WitsCode);
    }

    [Fact]
    public void WitsClock_MidnightLatencyClockStepAndLogRoundTrip()
    {
        var clock = new WitsClock();
        var profile = WitsMappingProfile.CreateDefault();
        var start = new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);
        WitsInboundPacket Parse(string fields, double seconds) => clock.Align(
            WitsCodec.TryParseInboundPacket(fields + "\n0108100\n0110120", profile, start.AddSeconds(seconds))!);
        var first = Parse("0105261231\n0106235959", 2);
        Assert.Equal(TimeSpan.FromSeconds(2), first.PcMinusGti);
        var next = Parse("0105270101\n0106000000", 3.75);
        Assert.Equal(start.AddSeconds(1), next.GtiTimestampUtc);
        Assert.Equal(start.AddSeconds(3), next.DepthTimeUtc);
        Assert.Equal(start.AddSeconds(3.75), next.ReceivedUtc);
        foreach (var invalid in new[] { "0105270101", "0106000000", "0105270229\n0106123456", "0105270101\n0106240000" })
        {
            var fallback = Parse(invalid, 4);
            Assert.Null(fallback.GtiTimestampUtc);
            Assert.Equal(fallback.ReceivedUtc, fallback.DepthTimeUtc);
            Assert.Equal(100d, fallback.BitMdM);
        }
        var step = Parse("010520270101\n0106000020", 5);
        Assert.Equal(TimeSpan.FromSeconds(-16), step.PcMinusGti);
        Assert.Equal(step.ReceivedUtc, step.DepthTimeUtc);
        var row = new TimeLogRecord { GtiTimestampUtc = next.GtiTimestampUtc,
            DepthReceivedUtc = next.ReceivedUtc, DepthTimeUtc = next.DepthTimeUtc };
        var xml = WitsmlXmlSerializer.SerializeTimeLog(new(), new(), "t", "t", [row, new()]);
        var rows = WitsmlXmlSerializer.DeserializeTimeLog(xml);
        Assert.Equal(row.GtiTimestampUtc, rows[0].GtiTimestampUtc);
        Assert.Equal(row.DepthReceivedUtc, rows[0].DepthReceivedUtc);
        Assert.Equal(row.DepthTimeUtc, rows[0].DepthTimeUtc);
        Assert.Null(rows[1].GtiTimestampUtc);
    }

    [Fact]
    public void WitsFeet_RoundTripAndDirectProvider()
    {
        var profile = WitsMappingProfile.CreateDefault();
        profile.LengthUnit = WitsLengthUnit.Feet;
        var depths = new SensorDepths(DepthSourceKind.Manual, 60.96, 30.48, 0, 0, 0, DateTimeOffset.UtcNow);
        string packet = WitsCodec.BuildTelemetryFramePacket(CreateTestFrame(DspFrameFormat.NdmGkRetr), depths, profile);
        Assert.Contains("0108100.00\r\n0110200.00", packet);
        var provider = new WitsDepthProvider { Profile = profile };
        Assert.True(provider.FeedWitsPacket(packet));
        Assert.Equal(30.48, provider.CurrentReading.BitMdM, 3);
        Assert.Equal(60.96, provider.CurrentReading.BottomHoleMdM, 3);
        Assert.NotNull(provider.CurrentReading.GtiTimestampUtc);
        Assert.Contains("010830.480", WitsCodec.BuildNormalizedMetricDepthPacket(60.96, 30.48));
    }

    [Fact]
    public void WitsMappingProfile_DefaultSaveLoad_AndUnitConversions_WorkAccurately()
    {
        string path = Path.Combine(_tempRoot, "wits_mapping.json");
        var profile = WitsMappingProfile.LoadOrCreate(path);
        Assert.True(File.Exists(path));
        Assert.NotNull(profile.FindByInternalKey("BottomHoleMd"));
        Assert.Equal("0110", profile.FindByInternalKey("BottomHoleMd")!.WitsCode);
        Assert.Equal("0716", profile.FindByInternalKey("OtkGrav")!.WitsCode);
        Assert.Equal("0810", profile.FindByInternalKey("GkZts")!.WitsCode);
        Assert.Equal("0910", profile.FindByInternalKey("EventText")!.WitsCode);

        // Customize units + custom mapping and verify JSON round-trip
        profile.LengthUnit = WitsLengthUnit.Feet;
        profile.PressureUnit = WitsPressureUnit.Psi;
        profile.ForceUnit = WitsForceUnit.KiloNewtons;
        profile.FindByInternalKey("GkZts")!.WitsCode = "0899";
        profile.Save(path);

        var reloaded = WitsMappingProfile.LoadOrCreate(path);
        Assert.Equal(WitsLengthUnit.Feet, reloaded.LengthUnit);
        Assert.Equal(WitsPressureUnit.Psi, reloaded.PressureUnit);
        Assert.Equal(WitsForceUnit.KiloNewtons, reloaded.ForceUnit);
        Assert.Equal("0899", reloaded.FindByInternalKey("GkZts")!.WitsCode);

        // Unit conversion round-trip checks: m <-> ft, MPa <-> psi, t <-> kN
        var lenMap = reloaded.FindByInternalKey("BottomHoleMd")!;
        double feet = reloaded.ConvertOutgoing(1000.0, lenMap);
        Assert.InRange(feet, 3280.80, 3280.88);
        Assert.Equal(1000.0, reloaded.ConvertIncoming(feet, lenMap), 3);

        var pressMap = reloaded.FindByInternalKey("PressNdm")!;
        double psi = reloaded.ConvertOutgoing(10.0, pressMap);
        Assert.InRange(psi, 1450.3, 1450.5);
        Assert.Equal(10.0, reloaded.ConvertIncoming(psi, pressMap), 3);

        var forceMap = reloaded.FindByInternalKey("WobNdm")!;
        double kn = reloaded.ConvertOutgoing(10.0, forceMap);
        Assert.InRange(kn, 98.05, 98.08);
        Assert.Equal(10.0, reloaded.ConvertIncoming(kn, forceMap), 3);
    }

    [Fact]
    public void WitsCodec_EncodesRecords07_08_09_WithDecimalDot_AndParsesInboundFeetToMeters()
    {
        var profile = WitsMappingProfile.CreateDefault();
        var depths = new SensorDepths(DepthSourceKind.Manual, 1500.5, 1500.25, 1487.75, 1486.25, 1498.25, DateTimeOffset.UtcNow);

        // Priority OTK (Record 07)
        var tf = new ToolfaceReading(12345, DspToolfaceChannel.Gravity, 0, 142.6, 95, 0.18);
        string tfPkt = WitsCodec.BuildPriorityToolfacePacket(tf, depths, profile);
        Assert.StartsWith("&&\r\n", tfPkt);
        Assert.EndsWith("!!\r\n", tfPkt);
        Assert.Contains("07081487.75\r\n", tfPkt);
        Assert.Contains("0716142.6\r\n", tfPkt);
        Assert.DoesNotContain(",", tfPkt);

        // Full Telemetry Frame (Record 07 + Record 08 including NDM)
        var frame = CreateTestFrame(DspFrameFormat.NdmGkRetr);
        string framePkt = WitsCodec.BuildTelemetryFramePacket(frame, depths, profile);
        Assert.Contains("01081500.25\r\n", framePkt);
        Assert.Contains("01101500.50\r\n", framePkt);
        Assert.NotNull(WitsCodec.TryParseInboundPacket(framePkt, profile)!.GtiTimestampUtc);
        Assert.Contains("071318.25\r\n", framePkt);
        Assert.Contains("0714127.40\r\n", framePkt);
        Assert.Contains("081064.50\r\n", framePkt);
        Assert.Contains("082019.10\r\n", framePkt);
        Assert.Contains("082518.50\r\n", framePkt);

        // Static Survey (Record 07)
        var station = new TrajectoryStationRecord
        {
            MdM = 1487.75,
            InclinationDeg = 18.25,
            AzimuthTrueDeg = 127.40,
            AzimuthMagDeg = 115.20,
            OtkStaticDeg = 44.5,
            GTotal = 1.0005,
            HTotal = 52400.0,
            DipCalcDeg = 72.15
        };
        string statPkt = WitsCodec.BuildStaticSurveyPacket(station, profile);
        Assert.Contains("07081487.75\r\n", statPkt);
        Assert.Contains("071318.25\r\n", statPkt);
        Assert.Contains("071952400.0\r\n", statPkt);

        // Service Event (Record 09)
        string evtPkt = WitsCodec.BuildServiceEventPacket(1500.25, "STATIC SURVEY OK", profile);
        Assert.Contains("09081500.25\r\n", evtPkt);
        Assert.Contains("0910STATIC SURVEY OK\r\n", evtPkt);

        // Inbound WITS in feet -> converted to meters
        var ftProfile = WitsMappingProfile.CreateDefault();
        ftProfile.LengthUnit = WitsLengthUnit.Feet;
        var parsed = WitsCodec.TryParseInboundPacket("&&\r\n01103280.84\r\n01083280.84\r\n!!\r\n", ftProfile);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.BottomHoleMdM);
        Assert.NotNull(parsed.BitMdM);
        Assert.InRange(parsed.BottomHoleMdM!.Value, 999.95, 1000.05);
        Assert.InRange(parsed.BitMdM!.Value, 999.95, 1000.05);
    }

    [Fact]
    public async Task WitsGateway_TcpServer_BroadcastsToMultipleClients_AndReceivesInboundDepth()
    {
        using var gateway = new WitsGatewayService();
        WitsInboundPacket? received = null;
        var rxTcs = new TaskCompletionSource<WitsInboundPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.PacketReceived += (_, pkt) =>
        {
            received = pkt;
            rxTcs.TrySetResult(pkt);
        };

        await gateway.StartAsync(new WitsGatewayConfig
        {
            Mode = WitsTransportMode.TcpServer,
            Host = "127.0.0.1",
            Port = 0
        });

        // Wait for TcpListener to bind ephemeral port
        for (int i = 0; i < 40 && gateway.ActualListeningPort == 0; i++)
            await Task.Delay(15);
        Assert.True(gateway.ActualListeningPort > 0);

        using var c1 = new TcpClient();
        using var c2 = new TcpClient();
        await c1.ConnectAsync(IPAddress.Loopback, gateway.ActualListeningPort);
        await c2.ConnectAsync(IPAddress.Loopback, gateway.ActualListeningPort);

        for (int i = 0; i < 40 && gateway.CurrentStats.ConnectedClients < 2; i++)
            await Task.Delay(15);
        Assert.Equal(2, gateway.CurrentStats.ConnectedClients);

        // Broadcast priority OTK to both connected clients
        bool enq = gateway.EnqueuePriorityToolface(
            new ToolfaceReading(100, DspToolfaceChannel.Magnetic, 1, 275.4, 91, 0.15),
            depths: null);
        Assert.True(enq);

        string s1 = await ReadUntilDelimiterAsync(c1.GetStream(), "!!");
        string s2 = await ReadUntilDelimiterAsync(c2.GetStream(), "!!");
        Assert.Contains("0717275.4", s1);
        Assert.Contains("0717275.4", s2);
        Assert.Equal(1, gateway.CurrentStats.TxPriorityOtkPackets);

        // Send inbound depth packet from client 1 -> gateway PacketReceived
        byte[] inbound = Encoding.ASCII.GetBytes("&&\r\n01102150.50\r\n01082148.00\r\n!!\r\n");
        await c1.GetStream().WriteAsync(inbound);
        await c1.GetStream().FlushAsync();

        var pkt = await rxTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(received);
        Assert.Equal(2150.50, pkt.BottomHoleMdM!.Value, 2);
        Assert.Equal(2148.00, pkt.BitMdM!.Value, 2);

        await gateway.StopAsync();
    }

    [Fact]
    public async Task WitsGateway_PriorityOtkChannel_PreemptsQueuedNormalFrames()
    {
        var openGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new InMemoryByteTransport("MOCK-WITS", openGate.Task);

        using var gateway = new WitsGatewayService(_ => transport);
        await gateway.StartAsync(new WitsGatewayConfig
        {
            Mode = WitsTransportMode.Serial,
            SerialPortName = "COM9",
            PriorityToolfaceEnabled = true
        });

        // Enqueue normal frames FIRST, then priority OTK while transport is still opening
        Assert.True(gateway.EnqueueRawPacket("&&\r\n081011.00\r\n!!\r\n", highPriority: false));
        Assert.True(gateway.EnqueueRawPacket("&&\r\n081022.00\r\n!!\r\n", highPriority: false));
        Assert.True(gateway.EnqueuePriorityToolface(
            new ToolfaceReading(200, DspToolfaceChannel.Gravity, 0, 88.5, 99, 0.1),
            depths: null));

        // Release transport -> TX loop starts draining; Priority OTK MUST go out first!
        openGate.SetResult();

        var sent = new List<string>(3);
        for (int i = 0; i < 3; i++)
        {
            byte[] chunk = await transport.ReadWrittenChunkAsync(TimeSpan.FromSeconds(3));
            sent.Add(Encoding.ASCII.GetString(chunk));
        }

        Assert.Contains("071688.5", sent[0]);
        Assert.Contains("081011.00", sent[1]);
        Assert.Contains("081022.00", sent[2]);
        Assert.Equal(1, gateway.CurrentStats.TxPriorityOtkPackets);
        Assert.Equal(3, gateway.CurrentStats.TxPackets);

        await gateway.StopAsync();
    }

    [Fact]
    public void DrillerPanelProtocols_Verify4ByteNashAnd6ByteThirdPartyFrames()
    {
        var item = new DrillerPanelDispatchItem(
            IsToolfaceOnly: true,
            ToolfaceDeg: 184.5,
            ToolfaceChannel: DspToolfaceChannel.Gravity,
            ReliabilityPct: 92,
            ZuDeg: 21.35,
            AzimuthDeg: 132.4,
            GkZts: 55.2,
            IsStaticMode: true,
            EnqueuedTicks: 0);

        // Protocol 1: «Наш ПБ» — 4-byte packets + 0xFD end-of-burst marker
        byte[] otkBurst = Nash4ByteProtocol.BuildToolfaceBurst(item);
        Assert.Equal(9, otkBurst.Length);
        Assert.Equal(Nash4ByteProtocol.EndOfBurstMarker, otkBurst[8]);
        Assert.True(Nash4ByteProtocol.TryVerify4BytePacket(otkBurst.AsSpan(0, 4), out byte addr0, out ushort raw0));
        Assert.Equal(Nash4ByteProtocol.AddrOtkGrav, addr0);
        Assert.Equal(1845, raw0);
        Assert.True(Nash4ByteProtocol.TryVerify4BytePacket(otkBurst.AsSpan(4, 4), out byte addr1, out ushort raw1));
        Assert.Equal(Nash4ByteProtocol.AddrStatus, addr1);
        Assert.Equal((ushort)(0x0100 | 92), raw1);

        // Full 21-byte burst
        byte[] fullBurst = Nash4ByteProtocol.BuildFullFrameBurst(item);
        Assert.Equal(21, fullBurst.Length);
        Assert.Equal(Nash4ByteProtocol.EndOfBurstMarker, fullBurst[20]);
        Assert.True(Nash4ByteProtocol.TryVerify4BytePacket(fullBurst.AsSpan(4, 4), out byte zuAddr, out ushort zuRaw));
        Assert.Equal(Nash4ByteProtocol.AddrZu, zuAddr);
        Assert.Equal(2135, zuRaw);

        // Corrupt checksum rejected
        byte[] bad4 = (byte[])otkBurst.Clone();
        bad4[3] ^= 0xFF;
        Assert.False(Nash4ByteProtocol.TryVerify4BytePacket(bad4.AsSpan(0, 4), out _, out _));

        // Protocol 2: «Сторонний ПБ» — 6-byte XOR frames + GET_DISP_POS response
        byte[] tf6 = ThirdParty6ByteProtocol.BuildToolfaceFrame(item);
        Assert.Equal(6, tf6.Length);
        Assert.Equal(ThirdParty6ByteProtocol.TxSync, tf6[0]);
        Assert.Equal(ThirdParty6ByteProtocol.CmdToolfaceGrav, tf6[1]);
        Assert.True(ThirdParty6ByteProtocol.TryParse6ByteResponse(tf6, out byte cmd6, out ushort data6, out bool ok6));
        Assert.Equal(ThirdParty6ByteProtocol.CmdToolfaceGrav, cmd6);
        Assert.Equal(1845, data6);
        Assert.True(ok6);

        byte[] poll6 = ThirdParty6ByteProtocol.BuildGetDispPosFrame();
        Assert.Equal(ThirdParty6ByteProtocol.CmdGetDispPos, poll6[1]);

        byte[] respOk = ThirdParty6ByteProtocol.BuildMockDisplayPosResponse(1235, ok: true);
        Assert.True(ThirdParty6ByteProtocol.TryParse6ByteResponse(respOk, out byte rCmd, out ushort rData, out bool rOk));
        Assert.Equal(ThirdParty6ByteProtocol.CmdGetDispPos, rCmd);
        Assert.Equal(1235, rData);
        Assert.True(rOk);

        // Corrupt XOR rejected
        byte[] bad6 = (byte[])respOk.Clone();
        bad6[5] ^= 0x01;
        Assert.False(ThirdParty6ByteProtocol.TryParse6ByteResponse(bad6, out _, out _, out _));
    }

    [Fact]
    public async Task DrillerPanelDriver_Nash4Byte_And_ThirdParty6Byte_DeliverAndPollCleanly()
    {
        // 1. Nash 4-byte zero-latency burst delivery
        var t4 = new InMemoryByteTransport("MOCK-PB4");
        using (var driver4 = new DrillerPanelDriver(_ => t4))
        {
            await driver4.StartAsync(new DrillerPanelConfig
            {
                TransportMode = DrillerPanelTransportMode.Serial,
                Protocol = DrillerPanelProtocolKind.Nash4Byte,
                InterFrameDelayMs = 0
            });

            for (int i = 0; i < 40 && !driver4.CurrentStatus.IsConnected; i++)
                await Task.Delay(15);
            Assert.True(driver4.CurrentStatus.IsConnected);

            Assert.True(driver4.PublishToolfaceZeroLatency(
                new ToolfaceReading(500, DspToolfaceChannel.Magnetic, 0, 312.5, 88, 0.12)));

            byte[] sent4 = await t4.ReadWrittenChunkAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(9, sent4.Length);
            Assert.Equal(Nash4ByteProtocol.EndOfBurstMarker, sent4[8]);
            AssertValidNash4BytePacket(sent4, 0, Nash4ByteProtocol.AddrOtkMag, 3125);
            Assert.Equal(1, driver4.CurrentStatus.TxToolfacePackets);

            await driver4.StopAsync();
        }

        // 2. Third-party 6-byte GET_DISP_POS polling + response status parsing
        var t6 = new InMemoryByteTransport("MOCK-PB6");
        using (var driver6 = new DrillerPanelDriver(_ => t6))
        {
            await driver6.StartAsync(new DrillerPanelConfig
            {
                TransportMode = DrillerPanelTransportMode.Serial,
                Protocol = DrillerPanelProtocolKind.ThirdParty6Byte,
                PollDisplayPosIntervalMs = 250
            });

            byte[] pollFrame = await t6.ReadWrittenChunkAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(6, pollFrame.Length);
            Assert.Equal(ThirdParty6ByteProtocol.CmdGetDispPos, pollFrame[1]);

            // Feed panel display response back (123.5 deg, OK)
            t6.EnqueueInbound(ThirdParty6ByteProtocol.BuildMockDisplayPosResponse(1235, ok: true));

            for (int i = 0; i < 60 && driver6.CurrentStatus.RxResponses == 0; i++)
                await Task.Delay(20);

            Assert.True(driver6.CurrentStatus.RxResponses >= 1);
            Assert.True(driver6.CurrentStatus.LastResponseOk);
            Assert.Equal("123.5° (OK)", driver6.CurrentStatus.DisplayPositionText);

            await driver6.StopAsync();
        }
    }

    [Fact]
    public async Task MainWindowViewModel_ZeroLatencyBypassesFrozenUiThread_AndRoutesInboundWitsDepth()
    {
        var fakeEngine = new TestableDspEngine();
        bool freezeUiThread = false;
        var deferredUiActions = new ConcurrentQueue<Action>();

        string stateFile = Path.Combine(_tempRoot, "state.json");
        using var vm = new MainWindowViewModel(
            engineFactory: _ => fakeEngine,
            uiDispatcher: action =>
            {
                if (freezeUiThread)
                    deferredUiActions.Enqueue(action);
                else
                    action();
            },
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true,
            stateFilePath: stateFile);

        // Wait for fake engine to attach
        for (int i = 0; i < 40 && !vm.IsConnected; i++)
            await Task.Delay(25);
        Assert.True(vm.IsConnected);

        // Start WITS Gateway TCP Server on ephemeral port and connect a rig client
        await vm.WitsGateway.StartAsync(new WitsGatewayConfig
        {
            Mode = WitsTransportMode.TcpServer,
            Host = "127.0.0.1",
            Port = 0,
            PriorityToolfaceEnabled = true
        });
        for (int i = 0; i < 40 && vm.WitsGateway.ActualListeningPort == 0; i++)
            await Task.Delay(15);

        using var rigWitsClient = new TcpClient();
        await rigWitsClient.ConnectAsync(IPAddress.Loopback, vm.WitsGateway.ActualListeningPort);
        for (int i = 0; i < 40 && vm.WitsGateway.CurrentStats.ConnectedClients < 1; i++)
            await Task.Delay(15);

        // Start a loopback TCP listener acting as a transparent Driller Panel converter
        using var panelListener = new TcpListener(IPAddress.Loopback, 0);
        panelListener.Start();
        int panelPort = ((IPEndPoint)panelListener.LocalEndpoint).Port;
        var panelAcceptTask = panelListener.AcceptTcpClientAsync();

        await vm.DrillerPanel.StartAsync(new DrillerPanelConfig
        {
            TransportMode = DrillerPanelTransportMode.TcpConverter,
            Protocol = DrillerPanelProtocolKind.Nash4Byte,
            TcpHost = "127.0.0.1",
            TcpPort = panelPort,
            InterFrameDelayMs = 0
        });

        using TcpClient panelServerConn = await panelAcceptTask.WaitAsync(TimeSpan.FromSeconds(3));
        for (int i = 0; i < 40 && !vm.DrillerPanel.CurrentStatus.IsConnected; i++)
            await Task.Delay(15);

        // FREEZE UI THREAD: no UI callbacks will execute from this moment!
        freezeUiThread = true;

        // Fire native ToolfaceReceived callback directly from DSP thread
        fakeEngine.EmitToolface(new ToolfaceReading(9000, DspToolfaceChannel.Gravity, 0, 217.5, 96, 0.2));

        // UI thread is frozen -> ViewModel UI counter did NOT update yet
        Assert.Equal(0, vm.ToolfaceUpdatesCount);

        // YET both Driller Panel (4-byte burst) and WITS Priority channel MUST receive the OTK immediately!
        byte[] pbBuf = await ReadExactBytesAsync(panelServerConn.GetStream(), 9);
        Assert.Equal(Nash4ByteProtocol.EndOfBurstMarker, pbBuf[8]);
        AssertValidNash4BytePacket(pbBuf, 0, Nash4ByteProtocol.AddrOtkGrav, 2175);

        string witsText = await ReadUntilDelimiterAsync(rigWitsClient.GetStream(), "!!");
        Assert.Contains("0716217.5", witsText);

        // Unfreeze UI thread and verify inbound WITS 0110/0108 depth routing + Manual isolation
        freezeUiThread = false;
        while (deferredUiActions.TryDequeue(out var act)) act();

        vm.ManualDepthInputM = 1100.0;
        vm.ApplyManualDepthCommand.Execute(null);
        Assert.Equal(1100.0, vm.BitMdM, 2);

        // Inbound WITS depth while in Manual mode MUST NOT overwrite Manual depth
        byte[] witsDepth1 = Encoding.ASCII.GetBytes("&&\r\n01101850.40\r\n01081849.20\r\n!!\r\n");
        await rigWitsClient.GetStream().WriteAsync(witsDepth1);
        await rigWitsClient.GetStream().FlushAsync();
        for (int i = 0; i < 40 && vm.WitsGateway.CurrentStats.RxPackets < 1; i++)
            await Task.Delay(15);
        Assert.Equal(1100.0, vm.BitMdM, 2);

        // Switch DepthDispatcher to WITS Level 0 -> next inbound WITS packet updates BitMdM
        await vm.DepthDispatcher.SwitchSourceAsync(DepthSourceKind.WitsLevel0);
        byte[] witsDepth2 = Encoding.ASCII.GetBytes("&&\r\n0105261214\r\n0106010203\r\n01101860.80\r\n01081860.25\r\n!!\r\n");
        await rigWitsClient.GetStream().WriteAsync(witsDepth2);
        await rigWitsClient.GetStream().FlushAsync();
        for (int i = 0; i < 40 && Math.Abs(vm.DepthDispatcher.CurrentDepths.BitMdM - 1860.25) > 0.01; i++)
            await Task.Delay(15);

        Assert.Equal(1860.25, vm.DepthDispatcher.CurrentDepths.BitMdM, 2);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 1, 2, 3, TimeSpan.Zero), vm.DepthDispatcher.CurrentDepths.GtiTimestampUtc);
        Assert.NotNull(vm.DepthDispatcher.CurrentDepths.ReceivedUtc);
        Assert.Equal(1860.80, vm.DepthDispatcher.CurrentDepths.BottomHoleMdM, 2);

        await vm.WitsGateway.StopAsync();
        await vm.DrillerPanel.StopAsync();
    }

    [Theory]
    [InlineData(DspFrameFormat.Geomash, 16, 31)]
    [InlineData(DspFrameFormat.GeomashRetr, 17, 33)]
    [InlineData(DspFrameFormat.Geomash256, 16, 31)]
    [InlineData(DspFrameFormat.Geomash256Retr, 17, 33)]
    public async Task Geomash_ZtsTelemetryUsesOwnVectorsAndDoesNotRequirePayloadCrc(
        DspFrameFormat format, int service, int vibr)
    {
        var engine = new TestableDspEngine();
        using var vm = new MainWindowViewModel(
            engineFactory: _ => engine, uiDispatcher: a => a(),
            usoScanner: () => new UsoProbeResult("COM4", true, 206, DspStatusCode.Ok),
            autoStart: true, stateFilePath: Path.Combine(_tempRoot, "geomash-state.json"));
        for (int i = 0; i < 40 && !vm.IsConnected; ++i) await Task.Delay(25);
        Assert.True(vm.IsConnected);
        var rel = Enumerable.Repeat((byte)98, 63).ToArray();
        // Old service/vibration locations now belong to counter/pause/payload.
        rel[2] = rel[3] = rel[4] = rel[5] = 1;
        var frame = CreateTestFrame(format) with { CrcValid = -1, ServiceMode = 2,
            VoltZts = 24.7, VibrZts = 45, Reliabilities = rel };
        engine.EmitFrame(frame);
        Assert.Equal("Н/Д", vm.CrcBadge);
        Assert.Equal(24.7, vm.VoltZts);
        Assert.Equal(45, vm.VibrZts);
        Assert.False(vm.IsVoltLowRel);
        Assert.False(vm.IsVibrLowRel);
        rel[service] = rel[vibr] = 10;
        engine.EmitFrame(frame with { Reliabilities = (byte[])rel.Clone() });
        Assert.True(vm.IsVoltLowRel);
        Assert.True(vm.IsVibrLowRel);
        vm.SelectedFormat = vm.FormatOptions.Single(option => option.Format == format);
        Assert.True(vm.IsGeomashTelemetry);
        vm.LogTabIndex = 3;
        var target = format is DspFrameFormat.GeomashRetr or DspFrameFormat.Geomash256Retr
            ? DspFrameFormat.GkRetr : DspFrameFormat.StdGk;
        vm.SelectedFormat = vm.FormatOptions.Single(option => option.Format == target);
        Assert.Equal(0, vm.LogTabIndex);
        Assert.False(vm.IsGeomashTelemetry);
        engine.EmitFrame(frame); // queued before the switch
        Assert.False(vm.IsGeomashTelemetry);
        Assert.Equal(0, vm.LogTabIndex);
    }

    private static void AssertValidNash4BytePacket(byte[] buffer, int offset, byte expectedAddr, ushort expectedRaw)
    {
        Assert.True(Nash4ByteProtocol.TryVerify4BytePacket(buffer.AsSpan(offset, 4), out byte addr, out ushort val));
        Assert.Equal(expectedAddr, addr);
        Assert.Equal(expectedRaw, val);
    }

    private static FrameSnapshot CreateTestFrame(DspFrameFormat fmt) => new(
        FrameNumber: 42,
        FormatId: fmt,
        IsStaticMode: false,
        ServiceMode: 0,
        PhasePolarity: 1,
        SyncCorrPct: 91,
        StepH: 1.923,
        LastPikDrift: 0,
        QualStat: 1,
        CrcValid: 1,
        OtkGravDeg: 142.6,
        OtkMagDeg: 145.0,
        OtkStatDeg: 142.0,
        ZuDeg: 18.25,
        AzRawDeg: 115.0,
        AzKorrDeg: 115.20,
        AzTrueDeg: 127.40,
        GkZts: 64.50,
        GTotal: 1.0002,
        Gx: 0.1,
        Gy: 0.2,
        Gz: 0.97,
        Hx: 12000,
        Hy: -4000,
        Hz: 50000,
        HTotal: 51575.0,
        DipCalcDeg: 72.10,
        RpmZts: 120,
        TempZts: 58.4,
        VoltZts: 24.15,
        VibrZts: 3,
        BatteryPct: 87,
        KksSignalMv: 12.5,
        ZuNdmDeg: 19.10,
        GkUpNdm: 52.30,
        GkDnNdm: 49.80,
        TempNdm: 60.1,
        RpmNdm: 118,
        WobNdm: 12.40,
        TorqueNdm: 4.85,
        PressNdm: 18.50,
        TokNdm: 15,
        PeakNdm: 1.2,
        DuNdm: 0.3,
        MahNdm: 22.0,
        Vectors5Bit: Array.Empty<byte>(),
        Reliabilities: Array.Empty<byte>());

    private static async Task<string> ReadUntilDelimiterAsync(NetworkStream stream, string delimiter)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sb = new StringBuilder();
        byte[] buf = new byte[512];
        while (!sb.ToString().Contains(delimiter, StringComparison.Ordinal))
        {
            int n = await stream.ReadAsync(buf.AsMemory(), cts.Token);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
        }
        return sb.ToString();
    }

    private static async Task<byte[]> ReadExactBytesAsync(NetworkStream stream, int count)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        byte[] result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(result.AsMemory(offset, count - offset), cts.Token);
            if (n <= 0) throw new EndOfStreamException("Unexpected EOF while reading exact bytes.");
            offset += n;
        }
        return result;
    }

    private sealed class InMemoryByteTransport : IByteTransport
    {
        private readonly Task? _openDelayTask;
        private readonly Channel<byte[]> _written = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private volatile bool _open;

        public InMemoryByteTransport(string label, Task? openDelayTask = null)
        {
            EndpointLabel = label;
            _openDelayTask = openDelayTask;
        }

        public bool IsConnected => _open;
        public string EndpointLabel { get; }

        public async Task OpenAsync(CancellationToken ct = default)
        {
            if (_openDelayTask is not null)
                await _openDelayTask.WaitAsync(ct);
            _open = true;
        }

        public async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            byte[] chunk = await _inbound.Reader.ReadAsync(ct);
            int toCopy = Math.Min(count, chunk.Length);
            Array.Copy(chunk, 0, buffer, offset, toCopy);
            return toCopy;
        }

        public Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct = default)
        {
            byte[] copy = new byte[count];
            Array.Copy(buffer, offset, copy, 0, count);
            _written.Writer.TryWrite(copy);
            return Task.CompletedTask;
        }

        public Task CloseAsync()
        {
            _open = false;
            return Task.CompletedTask;
        }

        public void EnqueueInbound(byte[] data) => _inbound.Writer.TryWrite(data);

        public async Task<byte[]> ReadWrittenChunkAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await _written.Reader.ReadAsync(cts.Token);
        }

        public void Dispose()
        {
            _open = false;
            _inbound.Writer.TryComplete();
            _written.Writer.TryComplete();
        }
    }

    private sealed class TestableDspEngine : IDspEngineClient
    {
        public bool IsRunning { get; private set; }
        public string SimdIsa => "TestStub";
        public double CurrentStepH => 1.923;
        public event EventHandler<ToolfaceReading>? ToolfaceReceived;
        public event EventHandler<VectorReading>? VectorDecoded { add { } remove { } }
        public event EventHandler<FrameSnapshot>? FrameCompleted;
        public event EventHandler<SignalSnapshot>? SignalBlockReceived { add { } remove { } }

        public DspStatusCode Configure(DspSettings settings) => DspStatusCode.Ok;
        public int LoadFirFile(string path) => 0;
        public DspStatusCode Start() { IsRunning = true; return DspStatusCode.Ok; }
        public void Stop() { IsRunning = false; }
        public DspStatusCode PushSamples(ReadOnlySpan<double> samples, bool overflowFlag = false) => DspStatusCode.Ok;
        public FrameSnapshot? GetLastFrame() => null;
        public DspStatusCode SetFrameMaxMode(bool enabled) => DspStatusCode.Ok;
        public void Dispose() { IsRunning = false; }

        public void EmitToolface(ToolfaceReading reading) => ToolfaceReceived?.Invoke(this, reading);
        public void EmitFrame(FrameSnapshot frame) => FrameCompleted?.Invoke(this, frame);
    }
}
