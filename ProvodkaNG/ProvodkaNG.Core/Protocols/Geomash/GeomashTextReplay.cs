using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace ProvodkaNG.Core.Protocols.Geomash;

/// <summary>Offline Net/Telemetry text replay. Own assembler; no hardware or project writes.</summary>
public sealed class GeomashTextReplay
{
    private readonly GeomashPacketAssembler _assembler = new();
    private readonly Queue<GeomashPacket> _expected = new();
    private uint? _counter;
    public event Action<GeomashPacket>? PacketReady;
    public int NetworkPackets { get; private set; }
    public int NetworkCrcErrors { get; private set; }
    public int TelemetryPackets { get; private set; }
    public int TelemetryCrcErrors { get; private set; }
    public int ReferenceMatches { get; private set; }
    public int ReferenceMismatches { get; private set; }
    public int ParseErrors { get; private set; }
    public int RepeatedBlocks => _assembler.RepeatedBlocks;

    public IEnumerable<string> ProcessLine(string line)
    {
        var messages = new List<string>();
        try
        {
            if (line.StartsWith("Net packet: ", StringComparison.Ordinal))
            {
                string hex = line[12..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].Replace(":", "");
                byte[] bytes = Convert.FromHexString(hex);
                if (bytes.Length != 27 || bytes[0] != 0xff || bytes[1] != 2)
                    throw new FormatException("Ожидался Net packet: ff:02 длиной 27 байт");
                uint counter = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(2));
                bool crc = GeomashNetworkCrc.IsValidReferencePacket(bytes);
                NetworkPackets++;
                if (!crc) NetworkCrcErrors++;
                messages.Add($"Net #{counter} · CRC32 {(crc ? "OK" : "ОШИБКА")} · Payload {Convert.ToHexString(bytes.AsSpan(15, 8))}");
                if (_counter == counter)
                {
                    messages.Add("Повтор сетевого счётчика: повторная сборка пропущена");
                    return messages;
                }
                if (_counter.HasValue && counter != unchecked(_counter.Value + 1))
                {
                    _assembler.Reset();
                    messages.Add("Разрыв сетевого счётчика: незавершённая сборка сброшена");
                }
                _counter = counter;
                int repeats = _assembler.RepeatedBlocks;
                var packet = _assembler.PushBlock(bytes.AsSpan(15, 8), sourceError: !crc);
                if (_assembler.RepeatedBlocks > repeats)
                    messages.Add("Повтор начального блока ГЕОМАШ: ожидание продолжения");
                if (packet is not null)
                {
                    TelemetryPackets++;
                    PacketReady?.Invoke(packet);
                    if (!packet.CrcValid) TelemetryCrcErrors++;
                    _expected.Enqueue(packet);
                    // Bound memory for arbitrary files without Telemetry reference lines.
                    if (_expected.Count > 1024) _expected.Dequeue();
                    string channels = string.Join(", ", packet.ChannelsRaw.Select((v, i) => $"Ch{i + 1}={v}"));
                    messages.Add($"FID {packet.Fid} · {packet.Data.Length} байт · {packet.Hex} · {packet.CrcStatus} " +
                        $"(расчёт {packet.CalculatedCrc16:X4}, пакет {packet.ExpectedCrc16:X4}) · padding {(packet.PaddingValid ? "OK" : "ОШИБКА")} · " +
                        $"{channels} (raw) · поле5={packet.StatusRaw?.ToString() ?? "—"} · повторы {packet.RepeatedBlocks}" +
                        (packet.SourceError ? " · ошибка CRC32 источника" : ""));
                }
            }
            else if (line.StartsWith("Telemetry packet: ", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @" : ([0-3]+) :: FID: (\d+) :: CRC: (\w+)");
                if (!match.Success || match.Groups[1].Length % 4 != 0)
                    throw new FormatException("Неверная строка Telemetry packet");
                string digits = match.Groups[1].Value;
                var bytes = new byte[digits.Length / 4];
                for (int i = 0; i < digits.Length; i++)
                    bytes[i / 4] |= (byte)((digits[i] - '0') << (6 - i % 4 * 2));
                bool matched = _expected.TryDequeue(out var packet) &&
                    packet.Fid == int.Parse(match.Groups[2].Value) && packet.Data.SequenceEqual(bytes);
                if (matched) ReferenceMatches++; else ReferenceMismatches++;
                messages.Add($"Сверка с Telemetry packet: {(matched ? "СОВПАДАЕТ" : "НЕ СОВПАДАЕТ")}");
            }
            else if (!string.IsNullOrWhiteSpace(line))
                throw new FormatException("Неизвестная строка журнала");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or IndexOutOfRangeException)
        {
            ParseErrors++;
            _assembler.Reset();
            messages.Add("Ошибка чтения: " + ex.Message);
        }
        return messages;
    }

    public string Summary => $"Net: {NetworkPackets}, ошибок CRC32: {NetworkCrcErrors}; " +
        $"телеметрия: {TelemetryPackets}, ошибок CRC16: {TelemetryCrcErrors}; повторов блоков: {RepeatedBlocks}; " +
        $"эталон: {ReferenceMatches} совпадений, {ReferenceMismatches} расхождений; ошибок чтения: {ParseErrors}";
}
