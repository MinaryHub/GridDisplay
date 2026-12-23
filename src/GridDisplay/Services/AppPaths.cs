namespace GridDisplay.Services;

/// <summary>
/// Resolves per-instance data directories and launch switches (<c>--profile</c>, <c>--set</c>).
///
/// Several copies of the wall commonly run side by side (one per monitor). Without a profile,
/// every copy shares one settings.json, one WebView2 user-data folder and one Updates folder,
/// which lets copies overwrite each other's settings or bring down the shared browser process.
/// Call <see cref="Initialize"/> once at the start of <c>Main</c>, before anything reads a path.
/// </summary>
public static class AppPaths
{
    public static string ProfileName { get; private set; } = string.Empty;
    public static bool HasProfile => ProfileName.Length > 0;
    public static string RequestedSet { get; private set; } = string.Empty;

    public static string BaseRoamingRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GridDisplay");

    public static string BaseLocalRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GridDisplay");

    public static string RoamingRoot { get; private set; } = BaseRoamingRoot;
    public static string LocalRoot { get; private set; } = BaseLocalRoot;

    public static void Initialize(string[] args)
    {
        var rawProfile = ReadOption(args, "--profile");
        var rawSet = ReadOption(args, "--set");

        ProfileName = rawProfile;
        RequestedSet = rawSet;

        if (string.IsNullOrWhiteSpace(rawProfile))
        {
            RoamingRoot = BaseRoamingRoot;
            LocalRoot = BaseLocalRoot;
            ProfileName = string.Empty;
            return;
        }

        var safe = SanitizeSegment(rawProfile);
        ProfileName = safe;
        RoamingRoot = Path.Combine(BaseRoamingRoot, "profiles", safe);
        LocalRoot = Path.Combine(BaseLocalRoot, "profiles", safe);
    }

    public static void AppendLaunchArguments(IList<string> argumentList)
    {
        if (HasProfile)
        {
            argumentList.Add("--profile");
            argumentList.Add(ProfileName);
        }
        if (!string.IsNullOrWhiteSpace(RequestedSet))
        {
            argumentList.Add("--set");
            argumentList.Add(RequestedSet);
        }
    }

    public static string BuildLaunchCommand(string exePath)
    {
        var cmd = $"\"{EscapeQuotes(exePath)}\"";
        if (HasProfile) cmd += $" --profile \"{EscapeQuotes(ProfileName)}\"";
        if (!string.IsNullOrWhiteSpace(RequestedSet)) cmd += $" --set \"{EscapeQuotes(RequestedSet)}\"";
        return cmd;
    }

    /// <summary>
    /// Reads either <c>--flag=value</c> or <c>--flag word1 word2</c> (stopping at the next
    /// switch starting with <c>--</c>), so unquoted multi-word names in shortcuts survive intact.
    /// </summary>
    private static string ReadOption(string[] args, string flag)
    {
        var prefix = flag + "=";
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg[prefix.Length..].Trim();

            if (!string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)) continue;

            var parts = new List<string>();
            for (int j = i + 1; j < args.Length; j++)
            {
                if (args[j].StartsWith("--", StringComparison.Ordinal)) break;
                parts.Add(args[j]);
            }
            return string.Join(' ', parts).Trim();
        }
        return string.Empty;
    }

    private static string SanitizeSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? string.Empty).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "default";
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }

    private static string EscapeQuotes(string value) => value.Replace("\"", "\\\"");
}
