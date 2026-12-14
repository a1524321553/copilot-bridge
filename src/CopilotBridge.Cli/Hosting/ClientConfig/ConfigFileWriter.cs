namespace CopilotBridge.Cli.Hosting.ClientConfig;

/// <summary>
/// Shared safe-write plumbing for configurators' <c>Apply</c>: back up the prior
/// file, then write the new content atomically (write a temp sibling, then move it
/// over the target) so a crash mid-write can never truncate the user's real config.
/// </summary>
internal static class ConfigFileWriter
{
    /// <summary>
    /// Apply a plan to disk. No-op plans (<see cref="ConfigPlan.IsNoOp"/>) write
    /// nothing. When the target already exists its prior content is copied to a
    /// sibling <c>&lt;name&gt;.bak</c> before the new content replaces it.
    /// </summary>
    /// <returns>The backup path written, or <c>null</c> if no backup was needed
    /// (new file or no-op).</returns>
    public static string? Write(ConfigPlan plan)
        => WriteAll(plan).FirstOrDefault();

    /// <summary>Apply every changed file in plan order and return all backup paths.</summary>
    public static IReadOnlyList<string> WriteAll(ConfigPlan plan)
    {
        if (plan.IsNoOp)
        {
            return [];
        }

        var backups = new List<string>();
        foreach (var file in plan.Files)
        {
            if (file.IsNoOp) continue;
            if (WriteFile(file) is { } backup) backups.Add(backup);
        }
        return backups;
    }

    private static string? WriteFile(ConfigFileEdit file)
    {
        var dir = Path.GetDirectoryName(file.TargetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string? backupPath = null;
        if (!file.IsNew && File.Exists(file.TargetPath))
        {
            // Single .bak, overwritten each run (matches Codex's own
            // .codex-global-state.json.bak convention). Preserves the last-known-good
            // file so a bad merge is one copy away from recovery.
            backupPath = file.TargetPath + ".bak";
            File.Copy(file.TargetPath, backupPath, overwrite: true);
        }

        // Atomic-ish replace: write a temp file in the same directory, flush, then
        // move it over the target. A same-directory move is atomic on NTFS and on
        // POSIX filesystems, so readers never observe a partially written file.
        var tempPath = file.TargetPath + ".tmp";
        File.WriteAllText(tempPath, file.NewContent);
        File.Move(tempPath, file.TargetPath, overwrite: true);

        return backupPath;
    }
}
