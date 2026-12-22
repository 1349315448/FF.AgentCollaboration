namespace FF.AgentCollaboration.Infrastructure.Processes;

// GUI launches often lack shell initialization. Re-evaluate on each probe so a
// newly installed runtime is visible without restarting or sourcing user scripts.
internal static class UnixCommandPath
{
    internal static IEnumerable<string> Directories(string? inherited)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string dir in (inherited ?? "").Split(':'))
            if (Path.IsPathFullyQualified(dir) && seen.Add(dir)) yield return dir;
        foreach (string dir in Candidates())
            if (Path.IsPathFullyQualified(dir) && !dir.Contains(':') && seen.Add(dir) && Directory.Exists(dir))
                yield return dir;
    }

    private static IEnumerable<string> Candidates()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Path.IsPathFullyQualified(home))
        {
            string Root(string variable, string fallback) =>
                Environment.GetEnvironmentVariable(variable) is { } value && Path.IsPathFullyQualified(value)
                    && !value.Contains(':') ? value : fallback;
            string data = Root("XDG_DATA_HOME", Path.Combine(home, ".local/share"));
            yield return Path.Combine(home, ".local/bin");
            yield return Path.Combine(Root("NPM_CONFIG_PREFIX", Path.Combine(home, ".npm-global")), "bin");
            yield return Path.Combine(Root("VOLTA_HOME", Path.Combine(home, ".volta")), "bin");
            yield return Path.Combine(Root("ASDF_DATA_DIR", Path.Combine(home, ".asdf")), "shims");
            yield return Path.Combine(Root("MISE_DATA_DIR", Path.Combine(data, "mise")), "shims");
            yield return Path.Combine(home, ".local/share/pnpm");
            string nvm = Root("NVM_DIR", Path.Combine(home, ".nvm"));
            yield return Path.Combine(nvm, "current/bin");
            string fnm = Root("FNM_DIR", Path.Combine(data, "fnm"));
            yield return Path.Combine(fnm, "aliases/default/bin");
            foreach (string bin in Versions(Path.Combine(nvm, "versions/node"), "bin")) yield return bin;
            foreach (string root in new[] { fnm, Path.Combine(home, ".fnm"), Path.Combine(home, "Library/Application Support/fnm") }.Distinct())
                foreach (string bin in Versions(Path.Combine(root, "node-versions"), "installation/bin")) yield return bin;
            yield return Path.Combine(home, ".linuxbrew/bin");
        }
        yield return "/opt/homebrew/bin";
        yield return "/usr/local/bin";
        yield return "/home/linuxbrew/.linuxbrew/bin";
        yield return "/usr/bin";
        yield return "/bin";
        yield return "/snap/bin";
    }

    private static IEnumerable<string> Versions(string root, string suffix)
    {
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.GetDirectories(root, "v*")
                .Select(dir => (dir, version: Version.TryParse(Path.GetFileName(dir)[1..], out var v) ? v : null))
                .Where(item => item.version != null).OrderByDescending(item => item.version)
                .Select(item => Path.Combine(item.dir, suffix));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An inaccessible optional installation must not prevent other probes.
            return [];
        }
    }
}
