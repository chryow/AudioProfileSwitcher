using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioProfileSwitcher;

public readonly record struct ReleaseCheckResult(
    bool UpdateAvailable,
    string LatestVersion,
    string ReleaseUrl,
    string? AssetName = null,
    string? AssetDownloadUrl = null,
    long AssetSizeBytes = 0,
    string? AssetSha256 = null,
    string? ChecksumsUrl = null,
    string? ReleaseNotes = null)
{
    public bool HasVerifiedDownload =>
        !string.IsNullOrEmpty(AssetName) &&
        !string.IsNullOrEmpty(AssetDownloadUrl) &&
        (!string.IsNullOrEmpty(AssetSha256) || !string.IsNullOrEmpty(ChecksumsUrl));
}

/// <summary>
/// Platform-independent profile, migration, device-relinking, fallback, layout, import/export,
/// update version parsing, and single-flight logic.
/// </summary>
public static class ProfileLogic
{
    private static readonly JsonSerializerOptions ExportJsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Extracts the endpoint GUID from Windows CoreAudio IDs such as
    /// "{0.0.0.00000000}.{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}", preserving 100% compatibility
    /// with existing config.json GUIDs, with a deterministic SHA-256 fallback for custom drivers.
    /// </summary>
    public static Guid ParseEndpointGuid(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return Guid.Empty;

        int lastOpen = endpointId.LastIndexOf('{');
        int lastClose = endpointId.LastIndexOf('}');
        if (lastOpen >= 0 && lastClose > lastOpen + 1)
        {
            var slice = endpointId.AsSpan(lastOpen + 1, lastClose - lastOpen - 1);
            if (Guid.TryParse(slice, out var parsed))
                return parsed;
        }

        if (Guid.TryParse(endpointId, out var direct))
            return direct;

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(endpointId.ToLowerInvariant()), hash);
        return new Guid(hash[..16]);
    }

    public static bool IsMeaningfulDeviceName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        !name.Equals("None", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("(Don't change)", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("(Same as output)", StringComparison.OrdinalIgnoreCase);

    /// <summary>Migrates legacy v1.1 config fields (FallbackCardId, CycleOutputIds, CycleInputIds) in place.</summary>
    public static bool MigrateConfig(AppConfig config)
    {
        bool changed = false;

        var mode = config.FallbackMode;
        if (mode == FallbackMode.SpecificCard)
        {
            if (!config.FallbackCardId.HasValue ||
                (config.Cards.Count > 0 && config.Cards.All(c => c.Id != config.FallbackCardId.Value)))
            {
                mode = FallbackMode.None;
                config.FallbackCardId = null;
                changed = true;
            }
        }
        else if (config.FallbackCardId.HasValue)
        {
            config.FallbackCardId = null;
            changed = true;
        }
        config.FallbackMode = mode;

        if (config.CycleOutputIds is { Count: > 0 } legacyOuts)
        {
            foreach (var id in legacyOuts)
            {
                if (config.CycleOutputs.Any(x => x.Id == id)) continue;
                var knownName = config.Cards
                    .Select(c => c.OutputId == id ? c.OutputName : (c.CommOutputId == id ? c.CommOutputName : null))
                    .FirstOrDefault(IsMeaningfulDeviceName) ?? "";
                config.CycleOutputs.Add(new CycleDeviceEntry { Id = id, Name = knownName });
            }
            config.CycleOutputIds = null;
            changed = true;
        }
        else if (config.CycleOutputIds != null)
        {
            config.CycleOutputIds = null;
            changed = true;
        }

        if (config.CycleInputIds is { Count: > 0 } legacyIns)
        {
            foreach (var id in legacyIns)
            {
                if (config.CycleInputs.Any(x => x.Id == id)) continue;
                var knownName = config.Cards
                    .Select(c => c.InputId == id ? c.InputName : null)
                    .FirstOrDefault(IsMeaningfulDeviceName) ?? "";
                config.CycleInputs.Add(new CycleDeviceEntry { Id = id, Name = knownName });
            }
            config.CycleInputIds = null;
            changed = true;
        }
        else if (config.CycleInputIds != null)
        {
            config.CycleInputIds = null;
            changed = true;
        }

        if (config.OutputVolumeOutOfRange() || config.InputVolumeOutOfRange())
        {
            foreach (var c in config.Cards)
            {
                if (c.OutputVolume.HasValue) c.OutputVolume = Math.Clamp(c.OutputVolume.Value, 0, 100);
                if (c.InputVolume.HasValue) c.InputVolume = Math.Clamp(c.InputVolume.Value, 0, 100);
            }
            changed = true;
        }

        string cleanWake = SanitizeWakePhrase(config.VoiceWakePhrase);
        if (!string.Equals(config.VoiceWakePhrase, cleanWake, StringComparison.Ordinal))
        {
            config.VoiceWakePhrase = cleanWake;
            changed = true;
        }

        int clampedConf = Math.Clamp(config.VoiceConfidencePercent, 50, 95);
        if (config.VoiceConfidencePercent != clampedConf)
        {
            config.VoiceConfidencePercent = clampedConf;
            changed = true;
        }

        int clampedDelay = Math.Clamp(config.PushReleaseDelayMs, 0, 500);
        if (config.PushReleaseDelayMs != clampedDelay)
        {
            config.PushReleaseDelayMs = clampedDelay;
            changed = true;
        }

        int clampedLock = Math.Clamp(config.MicVolumeLockPercent, 0, 100);
        if (config.MicVolumeLockPercent != clampedLock)
        {
            config.MicVolumeLockPercent = clampedLock;
            changed = true;
        }

        return changed;
    }

    private static bool OutputVolumeOutOfRange(this AppConfig config) =>
        config.Cards.Any(c => c.OutputVolume is < 0 or > 100);

    private static bool InputVolumeOutOfRange(this AppConfig config) =>
        config.Cards.Any(c => c.InputVolume is < 0 or > 100);

    public static bool CardIsActive(AudioCard c, AudioSnapshot s) =>
        (c.OutputId.HasValue || c.CommOutputId.HasValue || c.InputId.HasValue)
        && (!c.OutputId.HasValue || c.OutputId == s.DefaultOut)
        && (!c.CommOutputId.HasValue || c.CommOutputId == (s.DefaultCommOut ?? s.DefaultOut))
        && (!c.InputId.HasValue || c.InputId == s.DefaultIn);

    public static bool CardIsAvailable(AudioCard c, AudioSnapshot? s)
    {
        if (s == null) return true;
        return (!c.OutputId.HasValue || s.OutputIds.Contains(c.OutputId.Value))
            && (!c.CommOutputId.HasValue || s.OutputIds.Contains(c.CommOutputId.Value))
            && (!c.InputId.HasValue || s.InputIds.Contains(c.InputId.Value));
    }

    /// <summary>
    /// Relinks disconnected card, cycle-filter &amp; pinned voice-mic GUIDs when a connected device matches by full name,
    /// and backfills empty names on migrated cycle entries.
    /// </summary>
    public static bool RelinkByName(AppConfig config, AudioSnapshot snap, Action<string>? log = null)
    {
        bool changed = false;

        foreach (var card in config.Cards)
        {
            if (card.OutputId.HasValue && !snap.OutputIds.Contains(card.OutputId.Value) &&
                IsMeaningfulDeviceName(card.OutputName))
            {
                var match = FindByName(snap.OutputNames, card.OutputName);
                if (match.HasValue)
                {
                    card.OutputId = match.Value;
                    changed = true;
                    log?.Invoke($"Auto-relinked card '{card.Name}' output by name to {match.Value}.");
                }
            }

            if (card.CommOutputId.HasValue && !snap.OutputIds.Contains(card.CommOutputId.Value) &&
                IsMeaningfulDeviceName(card.CommOutputName))
            {
                var match = FindByName(snap.OutputNames, card.CommOutputName);
                if (match.HasValue)
                {
                    card.CommOutputId = match.Value;
                    changed = true;
                    log?.Invoke($"Auto-relinked card '{card.Name}' comm output by name to {match.Value}.");
                }
            }

            if (card.InputId.HasValue && !snap.InputIds.Contains(card.InputId.Value) &&
                IsMeaningfulDeviceName(card.InputName))
            {
                var match = FindByName(snap.InputNames, card.InputName);
                if (match.HasValue)
                {
                    card.InputId = match.Value;
                    changed = true;
                    log?.Invoke($"Auto-relinked card '{card.Name}' input by name to {match.Value}.");
                }
            }
        }

        if (config.VoiceInputDeviceId.HasValue &&
            !snap.InputIds.Contains(config.VoiceInputDeviceId.Value) &&
            IsMeaningfulDeviceName(config.VoiceInputDeviceName) &&
            !config.VoiceInputDeviceName.Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            var match = FindByName(snap.InputNames, config.VoiceInputDeviceName);
            if (match.HasValue)
            {
                config.VoiceInputDeviceId = match.Value;
                changed = true;
                log?.Invoke($"Auto-relinked voice mic '{config.VoiceInputDeviceName}' by name to {match.Value}.");
            }
        }

        if (RelinkCycleEntries(config.CycleOutputs, snap.OutputIds, snap.OutputNames, "output", log))
            changed = true;

        if (RelinkCycleEntries(config.CycleInputs, snap.InputIds, snap.InputNames, "input", log))
            changed = true;

        return changed;
    }

    private static bool RelinkCycleEntries(
        List<CycleDeviceEntry> entries,
        HashSet<Guid> connectedIds,
        Dictionary<Guid, string> connectedNames,
        string kind,
        Action<string>? log)
    {
        bool changed = false;
        foreach (var entry in entries)
        {
            if (connectedIds.Contains(entry.Id))
            {
                if (connectedNames.TryGetValue(entry.Id, out var liveName) &&
                    !string.Equals(entry.Name, liveName, StringComparison.Ordinal))
                {
                    entry.Name = liveName;
                    changed = true;
                }
            }
            else if (IsMeaningfulDeviceName(entry.Name))
            {
                var match = FindByName(connectedNames, entry.Name);
                if (match.HasValue)
                {
                    entry.Id = match.Value;
                    changed = true;
                    log?.Invoke($"Auto-relinked cycle {kind} '{entry.Name}' by name to {match.Value}.");
                }
            }
        }
        return changed;
    }

    private static Guid? FindByName(Dictionary<Guid, string> names, string target)
    {
        foreach (var kv in names)
        {
            if (kv.Value.Equals(target, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        }
        return null;
    }

    public static void RecordCardSwitch(AppConfig config, AudioCard target, AudioSnapshot? currentSnap)
    {
        var currentActive = config.Cards.FirstOrDefault(c => c.Id == config.ActiveCardId)
            ?? (currentSnap != null ? config.Cards.FirstOrDefault(c => CardIsActive(c, currentSnap)) : null);

        if (currentActive != null && currentActive.Id != target.Id)
        {
            config.PreviousCardId = currentActive.Id;
        }

        config.ActiveCardId = target.Id;
    }

    public static void HandleCardDeleted(AppConfig config, Guid deletedCardId)
    {
        if (config.ActiveCardId == deletedCardId) config.ActiveCardId = null;
        if (config.PreviousCardId == deletedCardId) config.PreviousCardId = null;
        if (config.FallbackCardId == deletedCardId)
        {
            config.FallbackCardId = null;
            if (config.FallbackMode == FallbackMode.SpecificCard)
                config.FallbackMode = FallbackMode.None;
        }
    }

    public static AudioCard? ResolveFallbackCard(
        AppConfig config,
        AudioSnapshot previous,
        AudioSnapshot now,
        IReadOnlySet<Guid> removedIds)
    {
        if (removedIds.Count == 0 || config.FallbackMode == FallbackMode.None)
            return null;

        var activeCard = config.Cards.FirstOrDefault(c => c.Id == config.ActiveCardId)
            ?? config.Cards.FirstOrDefault(c => CardIsActive(c, previous));
        if (activeCard == null)
            return null;

        bool lostDevice =
            (activeCard.OutputId.HasValue && removedIds.Contains(activeCard.OutputId.Value)) ||
            (activeCard.CommOutputId.HasValue && removedIds.Contains(activeCard.CommOutputId.Value)) ||
            (activeCard.InputId.HasValue && removedIds.Contains(activeCard.InputId.Value));
        if (!lostDevice)
            return null;

        Guid? fallbackId = config.FallbackMode switch
        {
            FallbackMode.PreviousCard => config.PreviousCardId,
            FallbackMode.SpecificCard => config.FallbackCardId,
            _ => null
        };

        if (!fallbackId.HasValue || fallbackId.Value == activeCard.Id)
            return null;

        var fallback = config.Cards.FirstOrDefault(c => c.Id == fallbackId.Value);
        if (fallback == null || !CardIsAvailable(fallback, now) || CardIsActive(fallback, now))
            return null;

        return fallback;
    }

    public static AudioCard? FindNextAvailableCard(
        IReadOnlyList<AudioCard> cards,
        AudioSnapshot? snap,
        Guid? activeCardId)
    {
        if (cards.Count == 0) return null;

        int start = -1;
        if (snap != null)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                if (CardIsActive(cards[i], snap)) { start = i; break; }
            }
        }
        if (start < 0 && activeCardId.HasValue)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                if (cards[i].Id == activeCardId.Value) { start = i; break; }
            }
        }

        for (int step = 1; step <= cards.Count; step++)
        {
            var next = cards[(start + step) % cards.Count];
            if (CardIsAvailable(next, snap))
                return next;
        }

        return null;
    }

    public static bool MatchesCycleFilter(Guid deviceId, string deviceName, IReadOnlyCollection<CycleDeviceEntry> filter)
    {
        if (filter.Count == 0) return true;
        foreach (var f in filter)
        {
            if (f.Id == deviceId) return true;
            if (IsMeaningfulDeviceName(f.Name) && deviceName.Equals(f.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static int SelectNextCycleIndex(
        IReadOnlyList<(Guid Id, string Name)> allDevices,
        Guid? currentDefaultId,
        IReadOnlyCollection<CycleDeviceEntry> filter)
    {
        var eligibleIndices = new List<int>(allDevices.Count);
        for (int i = 0; i < allDevices.Count; i++)
        {
            if (MatchesCycleFilter(allDevices[i].Id, allDevices[i].Name, filter))
                eligibleIndices.Add(i);
        }

        if (eligibleIndices.Count < 2) return -1;

        int pos = currentDefaultId.HasValue
            ? eligibleIndices.FindIndex(idx => allDevices[idx].Id == currentDefaultId.Value)
            : -1;

        return eligibleIndices[(pos + 1) % eligibleIndices.Count];
    }

    public static string? FindHotKeyConflict(AppConfig config, HotKeyTarget target, HotKeyBinding candidate)
    {
        bool candidateAllowsNoMod = target == HotKeyTarget.Mute && config.MicMuteMode != MicMuteMode.Toggle;
        bool candidateActive = candidateAllowsNoMod ? candidate.IsPushKeyEnabled : candidate.IsEnabled;
        if (!candidateActive) return null;

        static HotKeyBinding GetBinding(AppConfig cfg, HotKeyTarget t) => t switch
        {
            HotKeyTarget.Card => cfg.CardHotKey,
            HotKeyTarget.Output => cfg.OutputHotKey,
            HotKeyTarget.Input => cfg.InputHotKey,
            HotKeyTarget.ToggleWindow => cfg.ToggleWindowHotKey,
            _ => cfg.MuteHotKey
        };

        static string TargetName(AppConfig cfg, HotKeyTarget t) => t switch
        {
            HotKeyTarget.Card => "Cycle Cards",
            HotKeyTarget.Output => "Cycle Output",
            HotKeyTarget.Input => "Cycle Input",
            HotKeyTarget.ToggleWindow => "Show / Hide Window",
            _ => cfg.MicMuteMode switch
            {
                MicMuteMode.PushToMute => "Push-to-Mute",
                MicMuteMode.PushToTalk => "Push-to-Talk",
                _ => "Toggle Mic Mute"
            }
        };

        foreach (var other in Enum.GetValues<HotKeyTarget>())
        {
            if (other == target) continue;
            bool otherAllowsNoMod = other == HotKeyTarget.Mute && config.MicMuteMode != MicMuteMode.Toggle;
            var otherBinding = GetBinding(config, other);
            bool otherActive = otherAllowsNoMod ? otherBinding.IsPushKeyEnabled : otherBinding.IsEnabled;
            if (otherActive && otherBinding.Modifiers == candidate.Modifiers && otherBinding.Key == candidate.Key)
                return TargetName(config, other);
        }

        if (config.JumpHotKeysEnabled && config.CardHotKey.IsEnabled)
        {
            static bool IsJump(HotKeyBinding b, HotKeyModifiers mods) =>
                b.IsEnabled && b.Modifiers == mods && b.Key >= Keys.D1 && b.Key <= Keys.D9;

            if (target != HotKeyTarget.Card && IsJump(candidate, config.CardHotKey.Modifiers))
                return "Jump to card";

            if (target == HotKeyTarget.Card)
            {
                foreach (var other in Enum.GetValues<HotKeyTarget>())
                {
                    if (other != target && IsJump(GetBinding(config, other), candidate.Modifiers))
                        return TargetName(config, other);
                }
            }
        }

        return null;
    }

    /// <summary>Extracts a concise human label from Windows "Endpoint (Adapter)" device strings.</summary>
    public static string? ExtractShortDeviceName(string? fullName)
    {
        if (!IsMeaningfulDeviceName(fullName)) return null;
        var s = fullName!.Trim();

        int open = s.IndexOf('(');
        int close = s.LastIndexOf(')');
        if (open > 0 && close > open + 1)
        {
            string prefix = s[..open].Trim();
            string inner = s[(open + 1)..close].Trim();

            bool genericAdapter =
                inner.Contains("Realtek", StringComparison.OrdinalIgnoreCase) ||
                inner.Contains("High Definition Audio", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("Audio", StringComparison.OrdinalIgnoreCase) ||
                inner.Equals("USB Audio Device", StringComparison.OrdinalIgnoreCase);

            if (!genericAdapter && inner.Length <= 28)
                return inner;

            if (prefix.Length > 0)
                return prefix;
        }

        return s.Length <= 28 ? s : s[..27].TrimEnd() + "…";
    }

    public static string SuggestCardName(string? outputName, string? inputName, string? commOutputName = null)
    {
        string? shortOut = ExtractShortDeviceName(outputName);
        string? shortIn = ExtractShortDeviceName(inputName);
        string? shortComm = ExtractShortDeviceName(commOutputName);

        if (shortOut != null && shortIn != null)
        {
            if (shortOut.Equals(shortIn, StringComparison.OrdinalIgnoreCase))
                return shortOut;

            string combined = $"{shortOut} + {shortIn}";
            return combined.Length <= 32 ? combined : shortOut;
        }

        return shortOut ?? shortIn ?? shortComm ?? "New Card";
    }

    public static IReadOnlyList<string> SuggestCardNames(string? outputName, string? inputName, string? commOutputName = null)
    {
        var list = new List<string>(5);
        void AddUnique(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var trimmed = candidate.Trim();
            if (trimmed.Length == 0 || trimmed.Equals("New Card", StringComparison.OrdinalIgnoreCase)) return;
            if (!list.Any(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                list.Add(trimmed);
        }

        AddUnique(SuggestCardName(outputName, inputName, commOutputName));
        AddUnique(ExtractShortDeviceName(outputName));
        AddUnique(ExtractShortDeviceName(inputName));

        foreach (var preset in new[] { "Headset", "Speakers", "Desk", "Calls", "Gaming" })
        {
            if (list.Count >= 4) break;
            AddUnique(preset);
        }

        return list;
    }

    public static Point ComputeMuteBannerLocation(
        Rectangle workingArea,
        Size bannerSize,
        MuteBannerPosition position,
        float dpiScale,
        int? customX = null,
        int? customY = null)
    {
        if (position == MuteBannerPosition.Custom && customX.HasValue && customY.HasValue)
        {
            int cx = Math.Clamp(customX.Value, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - bannerSize.Width));
            int cy = Math.Clamp(customY.Value, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - bannerSize.Height));
            return new Point(cx, cy);
        }

        int padX = (int)Math.Round(16 * dpiScale);
        int padY = (int)Math.Round(14 * dpiScale);

        return position switch
        {
            MuteBannerPosition.TopRight => new Point(
                workingArea.Right - bannerSize.Width - padX,
                workingArea.Top + padY),
            MuteBannerPosition.BottomRight => new Point(
                workingArea.Right - bannerSize.Width - padX,
                workingArea.Bottom - bannerSize.Height - padY),
            _ => new Point(
                workingArea.Left + (workingArea.Width - bannerSize.Width) / 2,
                workingArea.Top + padY)
        };
    }

    public static int ClampWindowHeight(int? savedHeight, int minHeight = 420, int maxHeight = 1400, int defaultHeight = 620) =>
        Math.Clamp(savedHeight ?? defaultHeight, minHeight, Math.Max(minHeight, maxHeight));

    public static Point ClampWindowLocation(Point saved, Size windowSize, IReadOnlyList<Rectangle> workingAreas)
    {
        if (workingAreas.Count == 0) return saved;

        var winRect = new Rectangle(saved, windowSize);
        const int minVisibleW = 80;
        const int minVisibleH = 40;

        foreach (var area in workingAreas)
        {
            var inter = Rectangle.Intersect(winRect, area);
            if (inter.Width >= minVisibleW && inter.Height >= minVisibleH)
            {
                int clampedY = Math.Max(area.Top, saved.Y);
                return new Point(saved.X, clampedY);
            }
        }

        var fallback = workingAreas[0];
        int x = Math.Clamp(saved.X, fallback.Left, Math.Max(fallback.Left, fallback.Right - windowSize.Width));
        int y = Math.Clamp(saved.Y, fallback.Top, Math.Max(fallback.Top, fallback.Bottom - windowSize.Height));
        return new Point(x, y);
    }

    public static string ExportProfilesJson(AppConfig config)
    {
        var bundle = new ProfileExportBundle
        {
            Version = AppInfo.Version,
            ExportedAtUtc = DateTime.UtcNow,
            Cards = config.Cards,
            FallbackMode = config.FallbackMode,
            FallbackCardId = config.FallbackCardId,
            CycleOutputs = config.CycleOutputs,
            CycleInputs = config.CycleInputs
        };
        return JsonSerializer.Serialize(bundle, ExportJsonOpts);
    }

    public const int MaxProfileJsonBytes = 1024 * 1024; // 1 MiB
    public const int MaxUpdateResponseBytes = 256 * 1024; // 256 KiB
    public const int MaxChecksumsBytes = 16 * 1024; // 16 KiB
    public const long MinUpdateBinaryBytes = 64L * 1024; // 64 KiB
    public const long MaxUpdateBinaryBytes = 150L * 1024 * 1024; // 150 MiB
    public const int MaxReleaseNotesLength = 2400;
    public const int MaxImportedCards = 100;
    public const int MaxImportedCycleEntries = 200;
    public const int MaxNameLength = 128;

    private static readonly Regex MarkdownLinkRegex = new(
        @"\[([^\]\r\n]+)\]\([^\)\r\n]+\)",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(150));

    public static string SanitizeDisplayString(string? value, int maxLength = MaxNameLength, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char ch in value)
        {
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
            if (sb.Length >= maxLength) break;
        }
        var result = sb.ToString().Trim();
        return result.Length == 0 ? fallback : result;
    }

    /// <summary>
    /// Validates that a release URL points strictly to HTTPS on github.com under this repository's releases path.
    /// Prevents unsafe schemes (file://, UNC, custom protocol handlers) from ever reaching ShellExecute.
    /// </summary>
    public static string SanitizeReleaseUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return AppInfo.ReleasesPageUrl;
        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
            return AppInfo.ReleasesPageUrl;

        bool valid =
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            uri.AbsolutePath.StartsWith("/chryow/AudioProfileSwitcher/releases", StringComparison.OrdinalIgnoreCase);

        return valid ? uri.AbsoluteUri : AppInfo.ReleasesPageUrl;
    }

    /// <summary>
    /// Validates a GitHub release asset browser_download_url strictly under this repository's releases/download/ path.
    /// Returns null if the URL does not pass strict allowlist checks.
    /// </summary>
    public static string? SanitizeReleaseAssetUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
            return null;

        bool valid =
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.IsDefaultPort &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            uri.AbsolutePath.StartsWith("/chryow/AudioProfileSwitcher/releases/download/", StringComparison.OrdinalIgnoreCase);

        return valid ? uri.AbsoluteUri : null;
    }

    /// <summary>
    /// Validates every HTTP redirect hop when downloading a release binary or SHA256SUMS.txt.
    /// Only GitHub's own release download endpoints and CDN asset hosts over HTTPS are permitted.
    /// </summary>
    public static bool IsAllowedUpdateDownloadUri(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath.StartsWith("/chryow/AudioProfileSwitcher/releases/download/", StringComparison.OrdinalIgnoreCase);
        }

        return uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Imports cards and cycle filters from either a ProfileExportBundle or a full AppConfig JSON file,
    /// enforcing size/count/string bounds, merging new cards by ID, and relinking against connected devices.
    /// </summary>
    public static (int AddedCards, int AddedFilters) ImportProfilesJson(
        string json,
        AppConfig targetConfig,
        AudioSnapshot? currentSnap = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Empty profile file.");
        if (Encoding.UTF8.GetByteCount(json) > MaxProfileJsonBytes)
            throw new InvalidDataException($"Profile file exceeds the {MaxProfileJsonBytes / 1024} KB safety limit.");

        var bundle = JsonSerializer.Deserialize<ProfileExportBundle>(json, ExportJsonOpts)
            ?? throw new InvalidDataException("Empty profile file.");

        if (bundle.Cards.Count > MaxImportedCards)
            throw new InvalidDataException($"Profile file contains too many cards (max {MaxImportedCards}).");
        if (bundle.CycleOutputs.Count > MaxImportedCycleEntries || bundle.CycleInputs.Count > MaxImportedCycleEntries)
            throw new InvalidDataException($"Profile file contains too many cycle filter entries (max {MaxImportedCycleEntries}).");

        int addedCards = 0;
        foreach (var incoming in bundle.Cards)
        {
            if (incoming == null) continue;
            incoming.Name = SanitizeDisplayString(incoming.Name, MaxNameLength, "Untitled Card");
            incoming.OutputName = SanitizeDisplayString(incoming.OutputName, MaxNameLength, "None");
            incoming.CommOutputName = SanitizeDisplayString(incoming.CommOutputName, MaxNameLength, "None");
            incoming.InputName = SanitizeDisplayString(incoming.InputName, MaxNameLength, "None");
            if (incoming.OutputVolume.HasValue) incoming.OutputVolume = Math.Clamp(incoming.OutputVolume.Value, 0, 100);
            if (incoming.InputVolume.HasValue) incoming.InputVolume = Math.Clamp(incoming.InputVolume.Value, 0, 100);

            int existingIdx = targetConfig.Cards.FindIndex(c => c.Id == incoming.Id);
            if (existingIdx >= 0)
            {
                targetConfig.Cards[existingIdx] = incoming;
            }
            else
            {
                if (targetConfig.Cards.Count >= MaxImportedCards)
                    throw new InvalidDataException($"Cannot exceed {MaxImportedCards} total profile cards.");
                if (incoming.Id == Guid.Empty) incoming.Id = Guid.NewGuid();
                targetConfig.Cards.Add(incoming);
                addedCards++;
            }
        }

        int addedFilters = 0;
        foreach (var fo in bundle.CycleOutputs)
        {
            if (fo == null) continue;
            fo.Name = SanitizeDisplayString(fo.Name, MaxNameLength, "");
            if (targetConfig.CycleOutputs.Any(x => x.Id == fo.Id ||
                (IsMeaningfulDeviceName(fo.Name) && x.Name.Equals(fo.Name, StringComparison.OrdinalIgnoreCase))))
                continue;
            if (targetConfig.CycleOutputs.Count >= MaxImportedCycleEntries) break;
            targetConfig.CycleOutputs.Add(fo);
            addedFilters++;
        }

        foreach (var fi in bundle.CycleInputs)
        {
            if (fi == null) continue;
            fi.Name = SanitizeDisplayString(fi.Name, MaxNameLength, "");
            if (targetConfig.CycleInputs.Any(x => x.Id == fi.Id ||
                (IsMeaningfulDeviceName(fi.Name) && x.Name.Equals(fi.Name, StringComparison.OrdinalIgnoreCase))))
                continue;
            if (targetConfig.CycleInputs.Count >= MaxImportedCycleEntries) break;
            targetConfig.CycleInputs.Add(fi);
            addedFilters++;
        }

        if (bundle.FallbackMode == FallbackMode.PreviousCard && targetConfig.FallbackMode == FallbackMode.None)
        {
            targetConfig.FallbackMode = FallbackMode.PreviousCard;
        }
        else if (bundle.FallbackMode == FallbackMode.SpecificCard &&
                 bundle.FallbackCardId.HasValue &&
                 targetConfig.FallbackMode == FallbackMode.None &&
                 targetConfig.Cards.Any(c => c.Id == bundle.FallbackCardId.Value))
        {
            targetConfig.FallbackMode = FallbackMode.SpecificCard;
            targetConfig.FallbackCardId = bundle.FallbackCardId;
        }

        if (currentSnap != null)
        {
            RelinkByName(targetConfig, currentSnap);
        }

        return (addedCards, addedFilters);
    }

    public static string? NormalizeSha256Hex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var span = raw.AsSpan().Trim();
        if (span.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            span = span[7..].Trim();

        if (span.Length != 64) return null;
        var chars = new char[64];
        for (int i = 0; i < 64; i++)
        {
            char c = span[i];
            if (c >= '0' && c <= '9') chars[i] = c;
            else if (c >= 'a' && c <= 'f') chars[i] = c;
            else if (c >= 'A' && c <= 'F') chars[i] = (char)(c + 32);
            else return null;
        }
        return new string(chars);
    }

    /// <summary>Parses GNU sha256sum output ("&lt;64-hex&gt;  &lt;filename&gt;") and returns the normalized hash for assetName.</summary>
    public static string? ParseSha256Sums(string? content, string assetName)
    {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(assetName)) return null;

        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length < 66 || line[0] == '#') continue;

            int sep = 0;
            while (sep < line.Length && !char.IsWhiteSpace(line[sep])) sep++;
            if (sep != 64) continue;

            var hash = NormalizeSha256Hex(line[..64]);
            if (hash == null) continue;

            var fileToken = line[sep..].Trim().TrimStart('*');
            if (fileToken.StartsWith("./", StringComparison.Ordinal) || fileToken.StartsWith(".\\", StringComparison.Ordinal))
                fileToken = fileToken[2..];

            string fileNameOnly = Path.GetFileName(fileToken.Replace('\\', '/'));
            if (fileToken.Equals(assetName, StringComparison.OrdinalIgnoreCase) ||
                fileNameOnly.Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }
        return null;
    }

    /// <summary>
    /// Cross-checks GitHub API asset digest against SHA256SUMS.txt.
    /// Throws InvalidDataException if both exist and disagree.
    /// </summary>
    public static string? ResolveExpectedSha256(string? apiDigest, string? sumsFileHash)
    {
        var normalizedApi = NormalizeSha256Hex(apiDigest);
        var normalizedSums = NormalizeSha256Hex(sumsFileHash);

        if (normalizedApi != null && normalizedSums != null &&
            !normalizedApi.Equals(normalizedSums, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Release checksum mismatch between GitHub metadata and SHA256SUMS.txt.");
        }

        return normalizedSums ?? normalizedApi;
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{(bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB";
        return $"{(bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)} MB";
    }

    public static bool IsPathStrictlyInsideDirectory(string? filePath, string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        try
        {
            string fullFile = Path.GetFullPath(filePath);
            string fullDir = Path.GetFullPath(directoryPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return fullFile.Length > fullDir.Length && fullFile.StartsWith(fullDir, cmp);
        }
        catch
        {
            return false;
        }
    }

    public static string FormatReleaseNotesForDisplay(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown))
            return "Bug fixes and improvements.";

        string text = rawMarkdown.Replace("\r\n", "\n").Replace('\r', '\n');

        int downloadSection = text.IndexOf("Which file should I download?", StringComparison.OrdinalIgnoreCase);
        if (downloadSection > 0)
        {
            int cut = text.LastIndexOf("\n---", downloadSection, StringComparison.Ordinal);
            text = cut > 0 ? text[..cut] : text[..downloadSection];
        }

        var sb = new StringBuilder(Math.Min(text.Length, MaxReleaseNotesLength));
        var lines = text.Split('\n');
        bool prevBlank = true;

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line == "---" || line == "***") continue;

            if (line.Length == 0)
            {
                if (!prevBlank && sb.Length > 0)
                {
                    sb.Append("\r\n");
                    prevBlank = true;
                }
                continue;
            }

            // Clean light Markdown syntax into crisp plain text for the dark release notes box.
            while (line.StartsWith('#')) line = line[1..].TrimStart();
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = "• " + line[2..].TrimStart();
            else if (line.StartsWith("> ", StringComparison.Ordinal))
                line = line[2..].TrimStart();

            line = MarkdownLinkRegex.Replace(line, "$1");
            line = line.Replace("**", "").Replace("__", "").Replace("`", "");

            var cleanLine = new StringBuilder(line.Length);
            foreach (char ch in line)
            {
                if (!char.IsControl(ch)) cleanLine.Append(ch);
            }

            string finalLine = cleanLine.ToString().Trim();
            if (finalLine.Length == 0) continue;

            if (sb.Length + finalLine.Length + 2 > MaxReleaseNotesLength)
            {
                if (sb.Length == 0) sb.Append(finalLine.AsSpan(0, Math.Min(finalLine.Length, MaxReleaseNotesLength - 1)));
                sb.Append('…');
                break;
            }

            if (sb.Length > 0) sb.Append("\r\n");
            sb.Append(finalLine);
            prevBlank = false;
        }

        string result = sb.ToString().Trim();
        return result.Length == 0 ? "Bug fixes and improvements." : result;
    }

    public static ReleaseCheckResult ParseLatestRelease(
        string releaseJson,
        string currentVersion = AppInfo.Version,
        string? preferredAssetName = null)
    {
        if (Encoding.UTF8.GetByteCount(releaseJson) > MaxUpdateResponseBytes)
            throw new InvalidDataException("Update metadata response exceeded size limit.");

        using var doc = JsonDocument.Parse(releaseJson);
        var root = doc.RootElement;

        string rawTag = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? (tagProp.GetString() ?? "")
            : "";
        string tag = SanitizeDisplayString(rawTag, 32, "");

        string rawUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
            ? (urlProp.GetString() ?? "")
            : "";
        string url = SanitizeReleaseUrl(rawUrl);

        string? rawBody = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
            ? bodyProp.GetString()
            : null;
        string notes = FormatReleaseNotesForDisplay(rawBody);

        string targetAsset = string.IsNullOrWhiteSpace(preferredAssetName)
            ? AppInfo.PreferredAssetName
            : preferredAssetName;

        string? matchedAssetName = null;
        string? matchedAssetUrl = null;
        long matchedAssetSize = 0;
        string? matchedAssetSha256 = null;
        string? checksumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                string? name = asset.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(name)) continue;

                string? rawDownload = asset.TryGetProperty("browser_download_url", out var dlProp) && dlProp.ValueKind == JsonValueKind.String
                    ? dlProp.GetString()
                    : null;
                string? safeDownload = SanitizeReleaseAssetUrl(rawDownload);
                if (safeDownload == null) continue;

                if (name.Equals(AppInfo.ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = safeDownload;
                    continue;
                }

                if (name.Equals(targetAsset, StringComparison.OrdinalIgnoreCase))
                {
                    long size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize)
                        ? parsedSize
                        : 0;
                    if (size > 0 && (size < MinUpdateBinaryBytes || size > MaxUpdateBinaryBytes))
                        continue;

                    string? rawDigest = asset.TryGetProperty("digest", out var digestProp) && digestProp.ValueKind == JsonValueKind.String
                        ? digestProp.GetString()
                        : null;

                    matchedAssetName = name;
                    matchedAssetUrl = safeDownload;
                    matchedAssetSize = size;
                    matchedAssetSha256 = NormalizeSha256Hex(rawDigest);
                }
            }
        }

        string cleanLatest = tag.Trim().TrimStart('v', 'V');
        string cleanCurrent = currentVersion.Trim().TrimStart('v', 'V');

        int dashLatest = cleanLatest.IndexOf('-');
        if (dashLatest > 0) cleanLatest = cleanLatest[..dashLatest];
        int dashCurrent = cleanCurrent.IndexOf('-');
        if (dashCurrent > 0) cleanCurrent = cleanCurrent[..dashCurrent];

        bool updateAvailable = Version.TryParse(cleanLatest, out var latestVer) &&
                               Version.TryParse(cleanCurrent, out var curVer) &&
                               latestVer > curVer;

        string displayVersion = !string.IsNullOrEmpty(tag)
            ? tag
            : (Version.TryParse(cleanLatest, out var fallbackLatest) ? $"v{fallbackLatest}" : $"v{currentVersion}");

        return new ReleaseCheckResult(
            updateAvailable,
            displayVersion,
            url,
            matchedAssetName,
            matchedAssetUrl,
            matchedAssetSize,
            matchedAssetSha256,
            checksumsUrl,
            notes);
    }

    // ---- Offline Voice Control helpers ------------------------------------------------------

    public static string SanitizeWakePhrase(string? raw)
    {
        var spoken = SanitizeSpokenText(raw, maxLength: 32);
        return string.IsNullOrEmpty(spoken) ? "Audio" : spoken;
    }

    public static string SanitizeSpokenCardName(string? cardName) =>
        SanitizeSpokenText(cardName, maxLength: 48);

    private static string SanitizeSpokenText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        bool lastSpace = true;

        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch == '\'')
            {
                sb.Append(ch);
                lastSpace = false;
            }
            else if (!lastSpace)
            {
                sb.Append(' ');
                lastSpace = true;
            }

            if (sb.Length >= maxLength) break;
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Builds a deterministic phrase -> VoiceCommand map using the configured wake phrase
    /// and current profile cards (by spoken card name and slot numbers 1..9).
    /// </summary>
    public static Dictionary<string, VoiceCommand> BuildVoiceCommandMap(
        string? wakePhrase,
        IReadOnlyList<AudioCard> cards)
    {
        string wake = SanitizeWakePhrase(wakePhrase);
        var map = new Dictionary<string, VoiceCommand>(StringComparer.OrdinalIgnoreCase);

        void Add(string phrase, VoiceCommand cmd)
        {
            if (!string.IsNullOrWhiteSpace(phrase) && !map.ContainsKey(phrase))
                map[phrase] = cmd with { Phrase = phrase };
        }

        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            string spoken = SanitizeSpokenCardName(card.Name);
            if (!string.IsNullOrEmpty(spoken))
            {
                Add($"{wake} switch to {spoken}", new VoiceCommand(VoiceCommandKind.ActivateCard, card.Id));
                Add($"{wake} {spoken}", new VoiceCommand(VoiceCommandKind.ActivateCard, card.Id));
            }

            if (i < 9)
            {
                int slot = i + 1;
                Add($"{wake} card {slot}", new VoiceCommand(VoiceCommandKind.ActivateCard, card.Id));
                Add($"{wake} switch to card {slot}", new VoiceCommand(VoiceCommandKind.ActivateCard, card.Id));
            }
        }

        Add($"{wake} next card", new VoiceCommand(VoiceCommandKind.CycleCard));
        Add($"{wake} cycle card", new VoiceCommand(VoiceCommandKind.CycleCard));
        Add($"{wake} cycle cards", new VoiceCommand(VoiceCommandKind.CycleCard));

        Add($"{wake} next output", new VoiceCommand(VoiceCommandKind.CycleOutput));
        Add($"{wake} cycle output", new VoiceCommand(VoiceCommandKind.CycleOutput));
        Add($"{wake} next input", new VoiceCommand(VoiceCommandKind.CycleInput));
        Add($"{wake} cycle input", new VoiceCommand(VoiceCommandKind.CycleInput));

        Add($"{wake} mute", new VoiceCommand(VoiceCommandKind.MuteMic));
        Add($"{wake} mute mic", new VoiceCommand(VoiceCommandKind.MuteMic));
        Add($"{wake} mute microphone", new VoiceCommand(VoiceCommandKind.MuteMic));

        Add($"{wake} unmute", new VoiceCommand(VoiceCommandKind.UnmuteMic));
        Add($"{wake} unmute mic", new VoiceCommand(VoiceCommandKind.UnmuteMic));
        Add($"{wake} unmute microphone", new VoiceCommand(VoiceCommandKind.UnmuteMic));

        Add($"{wake} toggle mute", new VoiceCommand(VoiceCommandKind.ToggleMute));

        Add($"{wake} show window", new VoiceCommand(VoiceCommandKind.ShowWindow));
        Add($"{wake} open window", new VoiceCommand(VoiceCommandKind.ShowWindow));
        Add($"{wake} hide window", new VoiceCommand(VoiceCommandKind.HideWindow));
        Add($"{wake} close window", new VoiceCommand(VoiceCommandKind.HideWindow));

        return map;
    }

    /// <summary>
    /// Converts arbitrary WASAPI capture PCM (IEEE Float32 or signed PCM16, mono or multi-channel,
    /// any sample rate) into 16 kHz / 16-bit / Mono PCM suitable for System.Speech.
    /// </summary>
    public static byte[] ResampleTo16kMonoPcm16(
        ReadOnlySpan<byte> input,
        int sourceSampleRate,
        int channels,
        int bitsPerSample,
        bool isIeeeFloat)
    {
        if (input.IsEmpty || sourceSampleRate <= 0 || channels <= 0)
            return Array.Empty<byte>();

        int bytesPerSample = bitsPerSample / 8;
        int frameBytes = bytesPerSample * channels;
        if (frameBytes <= 0 || input.Length < frameBytes)
            return Array.Empty<byte>();

        int sourceFrames = input.Length / frameBytes;
        var mono = new float[sourceFrames];

        for (int f = 0; f < sourceFrames; f++)
        {
            float sum = 0f;
            int frameOffset = f * frameBytes;
            for (int c = 0; c < channels; c++)
            {
                int off = frameOffset + c * bytesPerSample;
                float sample;
                if (isIeeeFloat && bitsPerSample == 32)
                {
                    sample = BitConverter.ToSingle(input.Slice(off, 4));
                }
                else if (!isIeeeFloat && bitsPerSample == 16)
                {
                    sample = BitConverter.ToInt16(input.Slice(off, 2)) / 32768f;
                }
                else if (!isIeeeFloat && bitsPerSample == 32)
                {
                    sample = BitConverter.ToInt32(input.Slice(off, 4)) / 2147483648f;
                }
                else
                {
                    sample = 0f;
                }
                sum += sample;
            }
            mono[f] = sum / channels;
        }

        const int targetRate = 16000;
        int outFrames = Math.Max(1, (int)Math.Round(sourceFrames * (double)targetRate / sourceSampleRate));
        var output = new byte[outFrames * 2];
        double ratio = (double)sourceSampleRate / targetRate;

        for (int i = 0; i < outFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = (int)srcPos;
            float val;
            if (idx0 >= sourceFrames - 1)
            {
                val = mono[sourceFrames - 1];
            }
            else
            {
                float frac = (float)(srcPos - idx0);
                val = mono[idx0] + (mono[idx0 + 1] - mono[idx0]) * frac;
            }

            short s16 = (short)Math.Clamp((int)Math.Round(val * 32767f), short.MinValue, short.MaxValue);
            output[i * 2] = (byte)(s16 & 0xFF);
            output[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }

        return output;
    }

    // ---- Mic Volume Lock (Anti-AGC) helpers -------------------------------------------------

    /// <summary>
    /// Resolves the effective locked microphone percentage when Mic Volume Lock is enabled.
    /// If the active profile card specifies its own InputVolume, that card's volume takes precedence
    /// so switching cards preserves each microphone's calibrated gain while still blocking external AGC.
    /// </summary>
    public static int? ResolveEffectiveMicLockTarget(
        bool lockEnabled,
        int globalLockPercent,
        AudioCard? activeCard)
    {
        if (!lockEnabled) return null;
        int raw = activeCard?.InputVolume ?? globalLockPercent;
        return Math.Clamp(raw, 0, 100);
    }

    /// <summary>
    /// Returns true when the live Windows capture volume scalar has drifted at least 1% away
    /// from the locked target, avoiding infinite restore loops from audio-driver float rounding.
    /// </summary>
    public static bool ShouldEnforceMicVolumeLock(float currentScalar, int targetPercent)
    {
        if (float.IsNaN(currentScalar) || float.IsInfinity(currentScalar)) return false;
        float targetScalar = Math.Clamp(targetPercent, 0, 100) / 100f;
        return Math.Abs(currentScalar - targetScalar) >= 0.01f;
    }
}

/// <summary>
/// Thread-safe single-flight coalescer: ensures at most one refresh pass executes at a time,
/// coalescing concurrent callers into at most one trailing pass with OR-merged flags.
/// </summary>
public sealed class SingleFlightCoalescer
{
    private readonly object _gate = new();
    private readonly Func<bool, bool, Task> _runner;
    private Task? _inFlight;
    private bool _queued;
    private bool _queuedAllowAutoEvents;
    private bool _queuedForce;

    public SingleFlightCoalescer(Func<bool, bool, Task> runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public Task RunAsync(bool allowAutoEvents, bool force = false)
    {
        lock (_gate)
        {
            if (_inFlight != null)
            {
                _queued = true;
                _queuedAllowAutoEvents |= allowAutoEvents;
                _queuedForce |= force;
                return _inFlight;
            }

            _inFlight = ExecuteLoopAsync(allowAutoEvents, force);
            return _inFlight;
        }
    }

    private async Task ExecuteLoopAsync(bool allowAutoEvents, bool force)
    {
        bool curAuto = allowAutoEvents;
        bool curForce = force;

        while (true)
        {
            try
            {
                await _runner(curAuto, curForce);
            }
            catch (Exception)
            {
                lock (_gate)
                {
                    if (!_queued)
                    {
                        _inFlight = null;
                        throw;
                    }
                }
            }

            lock (_gate)
            {
                if (!_queued)
                {
                    _inFlight = null;
                    return;
                }

                curAuto = _queuedAllowAutoEvents;
                curForce = _queuedForce;
                _queued = false;
                _queuedAllowAutoEvents = false;
                _queuedForce = false;
            }
        }
    }
}

/// <summary>
/// Deterministic state machine for Global Push-to-Mute and Push-to-Talk with configurable
/// release-delay tail (prevents clipping the final syllable) and safe state restoration on mode switch / exit.
/// </summary>
public sealed class PushMicStateMachine
{
    private MicMuteMode _mode = MicMuteMode.Toggle;
    private int _releaseDelayMs = 150;
    private bool _engaged;
    private bool _preHoldMuted;
    private long _releaseAtMs = -1;

    public MicMuteMode Mode => _mode;
    public bool IsEngaged => _engaged;

    public int ReleaseDelayMs
    {
        get => _releaseDelayMs;
        set => _releaseDelayMs = Math.Clamp(value, 0, 500);
    }

    /// <summary>
    /// Transitions into a new mute mode and returns the target mute state to apply immediately (if any).
    /// Entering Push-to-Talk enforces resting muted state; leaving Push-to-Talk unmutes cleanly so the mic is never left stranded muted.
    /// </summary>
    public bool? SetMode(MicMuteMode nextMode)
    {
        if (_mode == nextMode) return null;

        bool? desired = null;
        if (_mode == MicMuteMode.PushToMute && _engaged)
        {
            desired = _preHoldMuted;
        }
        else if (_mode == MicMuteMode.PushToTalk && nextMode != MicMuteMode.PushToTalk)
        {
            desired = false;
        }

        _mode = nextMode;
        _engaged = false;
        _releaseAtMs = -1;
        _preHoldMuted = false;

        if (nextMode == MicMuteMode.PushToTalk)
        {
            desired = true;
        }

        return desired;
    }

    /// <summary>
    /// Processes the live hardware key-pressed state at timestamp <paramref name="nowMs"/> and
    /// returns the target mic mute state whenever a transition should be sent to CoreAudio.
    /// </summary>
    public bool? Update(bool isKeyDown, long nowMs, bool currentMicMuted)
    {
        if (_mode == MicMuteMode.Toggle) return null;

        if (_mode == MicMuteMode.PushToMute)
        {
            if (!_engaged)
            {
                if (!isKeyDown) return null;
                _engaged = true;
                _releaseAtMs = -1;
                _preHoldMuted = currentMicMuted;
                return true; // mute while held
            }

            if (isKeyDown)
            {
                _releaseAtMs = -1;
                return null;
            }

            if (_releaseDelayMs <= 0)
            {
                _engaged = false;
                _releaseAtMs = -1;
                return _preHoldMuted;
            }

            if (_releaseAtMs < 0)
            {
                _releaseAtMs = nowMs + _releaseDelayMs;
                return null;
            }

            if (nowMs >= _releaseAtMs)
            {
                _engaged = false;
                _releaseAtMs = -1;
                return _preHoldMuted;
            }

            return null;
        }

        // PushToTalk: resting muted, live while held (+ release delay tail)
        if (!_engaged)
        {
            if (!isKeyDown) return null;
            _engaged = true;
            _releaseAtMs = -1;
            return false; // unmute while held
        }

        if (isKeyDown)
        {
            _releaseAtMs = -1;
            return null;
        }

        if (_releaseDelayMs <= 0)
        {
            _engaged = false;
            _releaseAtMs = -1;
            return true;
        }

        if (_releaseAtMs < 0)
        {
            _releaseAtMs = nowMs + _releaseDelayMs;
            return null;
        }

        if (nowMs >= _releaseAtMs)
        {
            _engaged = false;
            _releaseAtMs = -1;
            return true;
        }

        return null;
    }

    /// <summary>Returns the safe mute state to apply when the application closes.</summary>
    public bool? GetShutdownRestoreMute()
    {
        if (_mode == MicMuteMode.PushToTalk) return false;
        if (_mode == MicMuteMode.PushToMute && _engaged) return _preHoldMuted;
        return null;
    }
}
