using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VisionInspectionApp.Models;

namespace VisionInspectionApp.Application.LightingController;

/// <summary>
/// ASCII protocol builder and response parser for VILIGHT VIL-SZ Series (4-channel).
/// Protocol format (hex ASCII):
/// - Write: SW[1-4][000-255][H|L]...E -> RIGHT / WRONG
/// - Read single: SR[1-4]E -> SR[1-4][000-255][H|L]E / WRONG
/// - Read all: SRAE -> SR([1-4][000-255][H|L])+E / WRONG
/// </summary>
public static class VilSzLightingProtocol
{
    public const int MaxChannels = 4;

    private static readonly Regex ExtractDataFrameRegex = new(
        @"SR(?:[1-4]\d{3}[HL])+E",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FullDataFrameRegex = new(
        @"^SR((?:[1-4]\d{3}[HL])+)E$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SegmentRegex = new(
        @"([1-4])(\d{3})([HL])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void ValidateChannel(int channelIndex)
    {
        if (channelIndex < 0 || channelIndex >= MaxChannels)
            throw new ArgumentOutOfRangeException(nameof(channelIndex), channelIndex, "VIL-SZ channel index must be 0-3.");
    }

    public static void ValidateBrightness(int brightness)
    {
        if (brightness < 0 || brightness > 255)
            throw new ArgumentOutOfRangeException(nameof(brightness), brightness, "Brightness must be 0-255.");
    }

    /// <summary>Build single-channel write frame: SW{ch 1-4}{brightness 000-255}{H|L}E.</summary>
    public static string BuildSetChannel(int channelIndex, int brightness, bool on)
    {
        ValidateChannel(channelIndex);
        ValidateBrightness(brightness);
        return $"SW{channelIndex + 1}{brightness.ToString("D3", CultureInfo.InvariantCulture)}{(on ? 'H' : 'L')}E";
    }

    /// <summary>Build multi-channel batch write frame: SW...E.</summary>
    public static string BuildSetChannelsBatch(IEnumerable<(int ChannelIndex, int Brightness, bool On)> channels)
    {
        if (channels == null)
            throw new ArgumentException("At least one channel must be specified.", nameof(channels));

        var sb = new StringBuilder("SW");
        int count = 0;
        foreach (var (channelIndex, brightness, on) in channels)
        {
            ValidateChannel(channelIndex);
            ValidateBrightness(brightness);
            sb.Append(channelIndex + 1);
            sb.Append(brightness.ToString("D3", CultureInfo.InvariantCulture));
            sb.Append(on ? 'H' : 'L');
            count++;
        }

        if (count == 0)
            throw new ArgumentException("At least one channel must be specified.", nameof(channels));

        sb.Append('E');
        return sb.ToString();
    }

    /// <summary>Build single-channel read frame: SR{ch 1-4}E.</summary>
    public static string BuildReadChannel(int channelIndex)
    {
        ValidateChannel(channelIndex);
        return $"SR{channelIndex + 1}E";
    }

    /// <summary>Build read-all frame: SRAE.</summary>
    public static string BuildReadAll() => "SRAE";

    /// <summary>
    /// Attempt to extract a complete VIL-SZ response frame (RIGHT, WRONG, or SR...E) from a raw buffer.
    /// Returns null if the buffer is incomplete (important for chunked Serial/TCP reads).
    /// </summary>
    public static string? TryExtractResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();

        if (trimmed.Contains("RIGHT", StringComparison.OrdinalIgnoreCase))
            return "RIGHT";

        if (trimmed.Contains("WRONG", StringComparison.OrdinalIgnoreCase))
            return "WRONG";

        var matches = ExtractDataFrameRegex.Matches(trimmed);
        if (matches.Count > 0)
        {
            return matches[^1].Value.ToUpperInvariant();
        }

        return null;
    }

    /// <summary>
    /// Parse a VIL-SZ response string into a <see cref="LightingCommandResult"/>.
    /// </summary>
    public static LightingCommandResult ParseResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return LightingCommandResult.Error("WRONG", raw ?? string.Empty);

        var extracted = TryExtractResponse(raw) ?? raw.Trim();

        if (extracted.Equals("RIGHT", StringComparison.OrdinalIgnoreCase))
            return LightingCommandResult.Ok(raw);

        if (extracted.Equals("WRONG", StringComparison.OrdinalIgnoreCase))
            return LightingCommandResult.Error("WRONG", raw);

        var fullMatch = FullDataFrameRegex.Match(extracted);
        if (fullMatch.Success)
        {
            var payload = fullMatch.Groups[1].Value;
            var state = new LightingControllerState();
            var updated = new HashSet<int>();

            foreach (Match seg in SegmentRegex.Matches(payload))
            {
                int chIndex = seg.Groups[1].Value[0] - '1';
                if (chIndex < 0 || chIndex >= MaxChannels)
                    continue;

                if (!int.TryParse(seg.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int brightness) ||
                    brightness < 0 || brightness > 255)
                {
                    return new LightingCommandResult
                    {
                        IsSuccess = false,
                        ErrorCode = "PARSE_ERROR",
                        ErrorMessage = $"Invalid VIL-SZ brightness value '{seg.Groups[2].Value}' for CH{chIndex + 1}.",
                        RawResponse = raw
                    };
                }

                bool isEnabled = char.ToUpperInvariant(seg.Groups[3].Value[0]) == 'H';
                state.Channels[chIndex].Brightness = brightness;
                state.Channels[chIndex].IsEnabled = isEnabled;
                updated.Add(chIndex);
            }

            if (updated.Count > 0)
                return LightingCommandResult.WithData(state, raw, updated);
        }

        return LightingCommandResult.Error("WRONG", raw);
    }
}

/// <summary>
/// Routes protocol extraction and response parsing to the selected lighting controller protocol.
/// </summary>
public static class LightingProtocolRouter
{
    public static string? TryExtractResponse(LightingControllerType controllerType, string raw) => controllerType switch
    {
        LightingControllerType.VilSz4Ch => VilSzLightingProtocol.TryExtractResponse(raw),
        _ => LightingProtocol.TryExtractResponse(raw)
    };

    public static LightingCommandResult ParseResponse(LightingControllerType controllerType, string raw) => controllerType switch
    {
        LightingControllerType.VilSz4Ch => VilSzLightingProtocol.ParseResponse(raw),
        _ => LightingProtocol.ParseResponse(raw)
    };
}
