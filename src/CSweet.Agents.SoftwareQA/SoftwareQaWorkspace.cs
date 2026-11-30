using System.IO.Compression;
using System.Security.Cryptography;
using CSweet.Agent.SDK;

namespace CSweet.Agents.SoftwareQA;

internal sealed record SoftwareQaWorkspace(GitWorkspaceResult Workspace, IReadOnlyDictionary<string, string> SourceHashes)
{
    internal static async Task<SoftwareQaWorkspace> PrepareAsync(Guid itemId, Guid repositoryId, string commit,
        long revision, string idempotencyKey, AgentRuntimeContext context, CancellationToken token)
    {
        var workspace = await context.Platform.Git.PrepareAsync(new(itemId, revision, idempotencyKey), token);
        if (workspace.WorkItemId != itemId || workspace.RepositoryId != repositoryId || workspace.Status != "Ready" ||
            !string.Equals(workspace.BaseCommitSha, commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The QA workspace does not match the published task revision.");

        workspace = await context.Platform.Git.MaterializeAsync(workspace, revision, token);
        var snapshot = await context.Platform.InvokeAsync<GitWorkspaceSyncRequest, GitWorkspaceSyncResult>(
            PlatformGitWorkspaceClient.SyncCapability,
            new(workspace.WorkspaceId, revision, "pull", $"workspace:{workspace.WorkspaceId:N}:pull:{revision}"), token);
        using var archive = new ZipArchive(new MemoryStream(snapshot.Archive
            ?? throw new InvalidDataException("The broker returned no exact QA source snapshot.")), ZipArchiveMode.Read);
        if (archive.Entries.Count > 50_000 || archive.Entries.Sum(entry => entry.Length) > 512L * 1024 * 1024)
            throw new InvalidDataException("The QA source snapshot exceeds its verification limits.");

        var hashes = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            if (entry.FullName.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)) ||
                entry.FullName.Equals(".csweet/qa-outcome.json", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Equals(".csweet/runtime-workspace.txt", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains('\\') || entry.FullName.Contains(':') ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("The QA source snapshot includes an unsafe path or link.");
            await using var source = entry.Open();
            if (!hashes.TryAdd(entry.FullName, Convert.ToHexString(await SHA256.HashDataAsync(source, token))))
                throw new InvalidDataException("The QA source snapshot includes duplicate files.");
        }
        var exact = new SoftwareQaWorkspace(workspace, hashes);
        await exact.VerifySourceUnchangedAsync(token);
        return exact;
    }

    internal async Task VerifySourceUnchangedAsync(CancellationToken token)
    {
        var root = Path.GetFullPath(Workspace.Path);
        foreach (var (relative, hash) in SourceHashes)
        {
            var file = Path.GetFullPath(Path.Combine(root, relative));
            if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("A QA source path escapes its assigned workspace.");
            for (var current = file; current is not null; current = Path.GetDirectoryName(current))
            {
                if (!File.Exists(current) && !Directory.Exists(current))
                    throw new InvalidOperationException("QA removed original source. A clean run of the exact revision is required.");
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("QA source paths cannot be symbolic links.");
                if (current == root) break;
            }
            await using var source = File.OpenRead(file);
            if (Convert.ToHexString(await SHA256.HashDataAsync(source, token)) != hash)
                throw new InvalidOperationException("QA changed original source. A clean run of the exact revision is required.");
        }
    }
}
