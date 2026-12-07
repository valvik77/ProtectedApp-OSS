using System.Security.Cryptography;
using ProtectedApp.Models;
using ProtectedApp.Services;
using Xunit;

namespace ProtectedApp.Vault.Tests;

/// <summary>
/// Regression corpus for malformed on-disk vault data. These tests deliberately use stable
/// mutations rather than a time-based fuzzer: every failure remains reproducible in CI.
/// </summary>
public sealed class VaultCorruptionRecoveryTests
{
    private const string VaultPassword = "Vault corruption test password 123!";

    [Fact]
    public async Task CorruptedAndTruncatedContainers_AreRejected_WithoutChangingTheOriginal()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var original = await File.ReadAllBytesAsync(fixture.VaultPath);
        var originalHash = SHA256.HashData(original);
        try
        {
            using var service = new VaultService();
            // The envelope (magic, KDF, wrapped key, lengths and encrypted index) must reject
            // any change at authentication time. File chunks are verified on first read below.
            var envelopeOffsets = new[] { 0, 8, 9, 13, 29, 41, 57, 89, 97, original.Length - 1 };
            foreach (var offset in envelopeOffsets.Distinct())
            {
                var mutated = original.ToArray();
                mutated[offset] ^= 0xA5;
                var path = fixture.PathFor($"mutated-{offset}.pavault");
                await File.WriteAllBytesAsync(path, mutated);
                CryptographicOperations.ZeroMemory(mutated);
                Assert.False(await service.VerifyVaultPasswordAsync(path, VaultPassword));
            }

            var payloadMutation = original.ToArray();
            var payloadOffset = payloadMutation.Length / 2;
            payloadMutation[payloadOffset] ^= 0xA5;
            var payloadPath = fixture.PathFor("mutated-payload.pavault");
            await File.WriteAllBytesAsync(payloadPath, payloadMutation);
            CryptographicOperations.ZeroMemory(payloadMutation);
            Assert.True(await service.VerifyVaultPasswordAsync(payloadPath, VaultPassword));
            using (var opened = await VaultFormatV3.OpenAsync(payloadPath, VaultPassword))
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    VaultFormatV3.ReadFileRangeAsync(opened, "payload.bin", 0, 64));

            foreach (var length in DistinctLengths(original.Length))
            {
                var path = fixture.PathFor($"truncated-{length}.pavault");
                await File.WriteAllBytesAsync(path, original.AsMemory(0, length).ToArray());
                Assert.False(await service.VerifyVaultPasswordAsync(path, VaultPassword));
            }

            Assert.False(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword + "wrong"));
            Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(original);
            CryptographicOperations.ZeroMemory(originalHash);
        }
    }

    [Fact]
    public async Task CorruptedJournals_AreRejected_AndNeverAlterThePrimaryVault()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var originalHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath));
        var journalPath = fixture.PathFor("recovery.pajournal");
        try
        {
            using var service = new VaultService();
            using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
            using var snapshot = new VaultJournalSnapshot((VaultJournalNode[])[
                new VaultJournalNode("note.txt", false, 5, DateTime.UtcNow, DateTime.UtcNow,
                    false, null, 0, new Dictionary<long, byte[]> { [0] = "hello"u8.ToArray() })
            ]);
            await VaultDeltaJournal.WriteAsync(journalPath, opened, snapshot);
            var journal = await File.ReadAllBytesAsync(journalPath);
            try
            {
                foreach (var length in DistinctLengths(journal.Length))
                    await AssertRejectsJournalAsync(service, fixture, opened, journalPath, journal.AsMemory(0, length).ToArray());

                var altered = journal.ToArray();
                altered[altered.Length / 2] ^= 0x5A;
                await AssertRejectsJournalAsync(service, fixture, opened, journalPath, altered);

                var extended = new byte[journal.Length + 1];
                journal.CopyTo(extended, 0);
                extended[^1] = 0xFF;
                await AssertRejectsJournalAsync(service, fixture, opened, journalPath, extended);
            }
            finally { CryptographicOperations.ZeroMemory(journal); }

            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));
            Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
        }
        finally { CryptographicOperations.ZeroMemory(originalHash); }
    }

    [Fact]
    public async Task EncryptedBackups_RejectTruncationAndDistributedMutations()
    {
        const string password = "Backup corruption test password 123!";
        var backup = await BackupService.CreateAsync(new BackupSnapshot { Version = 1 }, password);
        try
        {
            foreach (var length in DistinctLengths(backup.Length))
                await Assert.ThrowsAsync<InvalidDataException>(() => BackupService.ReadAsync(backup[..length], password));

            foreach (var offset in DistributedOffsets(backup.Length, 13))
            {
                var altered = backup.ToArray();
                altered[offset] ^= 0x3C;
                try
                {
                    await Assert.ThrowsAsync<InvalidDataException>(() => BackupService.ReadAsync(altered, password));
                }
                finally { CryptographicOperations.ZeroMemory(altered); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(backup); }
    }

    [Fact]
    public async Task InterruptedVirtualWrite_PreservesThePreviousVault_AndRemovesItsTemporaryFile()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var original = await File.ReadAllBytesAsync(fixture.VaultPath);
        var originalHash = SHA256.HashData(original);
        try
        {
            using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
            var source = new VaultFormatV3.VirtualEntrySource("interrupted.bin", false, 128,
                DateTime.UtcNow, DateTime.UtcNow,
                () => Task.FromResult<Stream>(new MemoryStream(new byte[64], writable: false)));

            await Assert.ThrowsAsync<IOException>(() => VaultFormatV3.WriteFromVirtualEntriesAsync(
                opened.Vault, (VaultFormatV3.VirtualEntrySource[])[source], fixture.VaultPath, opened.PasswordKey, opened.Salt, opened.DataKey,
                opened.TpmBinding, createRecoveryBackup: false));

            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));
            Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, ".vault.pavault.*.v3tmp"));

            using var service = new VaultService();
            Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(original);
            CryptographicOperations.ZeroMemory(originalHash);
        }
    }

    [Fact]
    public async Task UnsafeVirtualPaths_AreRejected_WithoutReplacingTheExistingVault()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var originalHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath));
        try
        {
            using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
            foreach (var unsafePath in new[] { "../escape.txt", "folder/../escape.txt", @"C:\outside.txt", "/outside.txt", "." })
            {
                var source = new VaultFormatV3.VirtualEntrySource(unsafePath, false, 0,
                    DateTime.UtcNow, DateTime.UtcNow,
                    () => Task.FromResult<Stream>(Stream.Null));
                await Assert.ThrowsAsync<InvalidDataException>(() => VaultFormatV3.WriteFromVirtualEntriesAsync(
                    opened.Vault, (VaultFormatV3.VirtualEntrySource[])[source], fixture.VaultPath, opened.PasswordKey, opened.Salt, opened.DataKey,
                    opened.TpmBinding, createRecoveryBackup: false));
            }

            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));
            Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, ".vault.pavault.*.v3tmp"));
            using var service = new VaultService();
            Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
        }
        finally { CryptographicOperations.ZeroMemory(originalHash); }
    }

    [Fact]
    public async Task CollidingVirtualPaths_AreRejectedBeforeCreatingATemporaryVault()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var originalHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath));
        try
        {
            using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
            var sources = new[]
            {
                new VaultFormatV3.VirtualEntrySource("report.txt", false, 0, DateTime.UtcNow, DateTime.UtcNow,
                    () => Task.FromResult<Stream>(Stream.Null)),
                new VaultFormatV3.VirtualEntrySource("REPORT.TXT", false, 0, DateTime.UtcNow, DateTime.UtcNow,
                    () => Task.FromResult<Stream>(Stream.Null))
            };

            await Assert.ThrowsAsync<InvalidDataException>(() => VaultFormatV3.WriteFromVirtualEntriesAsync(
                opened.Vault, sources, fixture.VaultPath, opened.PasswordKey, opened.Salt, opened.DataKey,
                opened.TpmBinding, createRecoveryBackup: false));

            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));
            Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, ".vault.pavault.*.v3tmp"));
        }
        finally { CryptographicOperations.ZeroMemory(originalHash); }
    }

    [Fact]
    public async Task VirtualEntryLimit_AcceptsTwentyThousandAndRejectsTheNextBeforeWriting()
    {
        const int maximumEntries = 20_000;
        await using var fixture = await VaultFixture.CreateAsync();
        using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
        var timestamp = DateTime.UtcNow;
        var accepted = Enumerable.Range(0, maximumEntries)
            .Select(index => new VaultFormatV3.VirtualEntrySource($"directory-{index:D5}", true, 0,
                timestamp, timestamp, null!))
            .ToArray();
        var acceptedPath = fixture.PathFor("limit-accepted.pavault");

        await VaultFormatV3.WriteFromVirtualEntriesAsync(opened.Vault, accepted, acceptedPath,
            opened.PasswordKey, opened.Salt, opened.DataKey, opened.TpmBinding, createRecoveryBackup: false);
        using (var verified = await VaultFormatV3.OpenAsync(acceptedPath, VaultPassword))
            Assert.Equal(maximumEntries, verified.Index.Entries.Count);

        var rejected = accepted.Append(new VaultFormatV3.VirtualEntrySource("directory-20000", true, 0,
            timestamp, timestamp, null!)).ToArray();
        var rejectedPath = fixture.PathFor("limit-rejected.pavault");
        await Assert.ThrowsAsync<InvalidDataException>(() => VaultFormatV3.WriteFromVirtualEntriesAsync(
            opened.Vault, rejected, rejectedPath, opened.PasswordKey, opened.Salt, opened.DataKey,
            opened.TpmBinding, createRecoveryBackup: false));
        Assert.False(File.Exists(rejectedPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, ".limit-rejected.pavault.*.v3tmp"));
    }

    [Fact]
    public async Task PendingWriteRecovery_RestoresOnlyTheAuthenticatedMatchingTemporary()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        var temporaryPath = fixture.PathFor(".vault.pavault.interrupted.v3tmp");
        File.Move(fixture.VaultPath, temporaryPath);

        using var service = new VaultService();
        var vault = await service.LoadVaultAsync(temporaryPath, VaultPassword);
        Assert.NotNull(vault);
        vault.VaultFilePath = fixture.VaultPath;

        var candidates = service.FindPendingWriteRecovery(vault);
        var candidate = Assert.Single(candidates);
        Assert.Equal(temporaryPath, candidate.TemporaryPath, ignoreCase: true);
        var wrongPassword = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword + "wrong");
        Assert.False(wrongPassword.Restored);
        Assert.False(wrongPassword.PasswordVerified);
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.True(File.Exists(temporaryPath));

        var otherVault = new VaultContainer { Id = Guid.NewGuid(), VaultFilePath = fixture.VaultPath };
        var mismatchedVault = await service.RestorePendingWriteAsync(otherVault, candidate, VaultPassword);
        Assert.False(mismatchedVault.Restored);
        Assert.True(mismatchedVault.PasswordVerified);
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.True(File.Exists(temporaryPath));

        var restored = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword);
        Assert.True(restored.Restored, restored.Error);
        Assert.True(restored.PasswordVerified);
        Assert.True(File.Exists(fixture.VaultPath));
        Assert.False(File.Exists(temporaryPath));
        Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
    }

    [Fact]
    public async Task PendingWriteRecovery_RejectsCorruptedPayloadBeforeRestoring()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var service = new VaultService();
        var vault = await service.LoadVaultAsync(fixture.VaultPath, VaultPassword);
        Assert.NotNull(vault);
        vault.VaultFilePath = fixture.VaultPath;

        // Flip a byte inside the ciphertext of the payload's first block, located through
        // the authenticated index, so the mutation cannot land in the header or index.
        long chunkByte;
        using (var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword))
        {
            var chunk = opened.Index.Entries.Single(entry => entry.Path.EndsWith("payload.bin")).Chunks[0];
            chunkByte = opened.Header.HeaderSize + chunk.Offset + chunk.CipherLength / 2;
        }
        var temporaryPath = fixture.PathFor(".vault.pavault.corrupted.v3tmp");
        File.Move(fixture.VaultPath, temporaryPath);
        await FlipByteAsync(temporaryPath, chunkByte);

        var candidate = Assert.Single(service.FindPendingWriteRecovery(vault));
        var result = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword);

        Assert.False(result.Restored);
        Assert.True(result.PasswordVerified);
        Assert.Contains("bloques", result.Error);
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.True(File.Exists(temporaryPath));
    }

    [Fact]
    public async Task PendingWriteRecovery_CorruptedIndexIsNotReportedAsWrongPassword()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var service = new VaultService();
        var vault = await service.LoadVaultAsync(fixture.VaultPath, VaultPassword);
        Assert.NotNull(vault);
        vault.VaultFilePath = fixture.VaultPath;

        long indexByte;
        using (var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword))
            // Index layout: nonce (12) + tag (16) + ciphertext, right after the data area.
            indexByte = opened.Header.HeaderSize + opened.Header.DataLength + 12 + 16 + opened.Header.IndexLength / 2;
        var temporaryPath = fixture.PathFor(".vault.pavault.index.v3tmp");
        File.Move(fixture.VaultPath, temporaryPath);
        await FlipByteAsync(temporaryPath, indexByte);
        var candidate = Assert.Single(service.FindPendingWriteRecovery(vault));

        var wrongPassword = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword + "wrong");
        Assert.False(wrongPassword.PasswordVerified);

        var result = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword);
        Assert.False(result.Restored);
        Assert.True(result.PasswordVerified);
        Assert.Contains("índice", result.Error);
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.True(File.Exists(temporaryPath));
    }

    [Fact]
    public async Task PendingWriteRecovery_ReportsProgressAndHonoursCancellation()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var service = new VaultService();
        var vault = await service.LoadVaultAsync(fixture.VaultPath, VaultPassword);
        Assert.NotNull(vault);
        vault.VaultFilePath = fixture.VaultPath;
        var temporaryPath = fixture.PathFor(".vault.pavault.cancel.v3tmp");
        File.Move(fixture.VaultPath, temporaryPath);
        var candidate = Assert.Single(service.FindPendingWriteRecovery(vault));

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.RestorePendingWriteAsync(vault, candidate, VaultPassword, null, cancelled.Token));
        }
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.True(File.Exists(temporaryPath));

        var reported = new List<int>();
        var restored = await service.RestorePendingWriteAsync(vault, candidate, VaultPassword,
            new SynchronousProgress<int>(reported.Add));
        Assert.True(restored.Restored, restored.Error);
        Assert.Equal(0, reported[0]);
        Assert.Equal(100, reported[^1]);
        Assert.Equal(reported.Order(), reported);
    }

    private static async Task FlipByteAsync(string path, long position)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        stream.Position = position;
        var value = stream.ReadByte();
        Assert.NotEqual(-1, value);
        stream.Position = position;
        stream.WriteByte((byte)(value ^ 0xA5));
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public async Task PendingWriteRecovery_IgnoresInvalidAndNonMissingCandidates()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var service = new VaultService();
        var vault = await service.LoadVaultAsync(fixture.VaultPath, VaultPassword);
        Assert.NotNull(vault);
        vault.VaultFilePath = fixture.VaultPath;

        var invalidPath = fixture.PathFor(".vault.pavault.invalid.v3tmp");
        await File.WriteAllBytesAsync(invalidPath, RandomNumberGenerator.GetBytes(128));
        Assert.Empty(service.FindPendingWriteRecovery(vault));

        File.Delete(fixture.VaultPath);
        Assert.Empty(service.FindPendingWriteRecovery(vault));
    }

    [Fact]
    public async Task ScheduledBackup_IsByteIdenticalAndAuthenticatesAfterCreation()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
        var vault = opened.Vault;
        vault.VaultFilePath = fixture.VaultPath;
        var backupRoot = fixture.PathFor("scheduled-backups");
        using var service = new VaultService();

        var result = await service.CreateScheduledBackupAsync(vault, backupRoot, retentionCount: 2);
        Assert.True(result.Success, result.Error);
        var version = Assert.Single(service.ListScheduledBackups(vault, backupRoot));
        Assert.True(version.EnvelopeValid);
        Assert.Equal(SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)),
            SHA256.HashData(await File.ReadAllBytesAsync(version.Path)));

        var validation = await service.ValidateScheduledBackupAsync(vault, version.Path, VaultPassword);
        Assert.True(validation.BackupValid, validation.Message);
        Assert.True(validation.PrimaryValid, validation.Message);
    }

    [Fact]
    public async Task ScheduledBackup_RestoresOverACorruptedContainer_AndPreservesTheReplacedFile()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        VaultContainer vault;
        // Read the metadata and release the handle: an open container blocks
        // both the corruption below and the restore's own file replacement.
        using (var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword))
        {
            vault = opened.Vault;
        }
        vault.VaultFilePath = fixture.VaultPath;
        var backupRoot = fixture.PathFor("scheduled-backups");
        using var service = new VaultService();

        var created = await service.CreateScheduledBackupAsync(vault, backupRoot, retentionCount: 2);
        Assert.True(created.Success, created.Error);
        var version = Assert.Single(service.ListScheduledBackups(vault, backupRoot));
        var expectedHash = SHA256.HashData(await File.ReadAllBytesAsync(version.Path));

        // Corrupt the primary container so the restore has to replace it.
        await File.WriteAllBytesAsync(fixture.VaultPath, RandomNumberGenerator.GetBytes(4096));

        var restore = await service.RestoreScheduledBackupAsync(vault, version.Path, VaultPassword);
        Assert.True(restore.Success, restore.Error);
        Assert.Null(service.LastError);
        Assert.Equal(expectedHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.VaultPath)));

        // The corrupted container is kept beside the restored one, not deleted.
        Assert.NotNull(restore.PreservedPrimaryPath);
        Assert.True(File.Exists(restore.PreservedPrimaryPath));
        Assert.Contains("corrupt", Path.GetFileName(restore.PreservedPrimaryPath!), StringComparison.Ordinal);

        // The restored container opens with the original password.
        using var reopened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
        Assert.Equal(vault.Id, reopened.Vault.Id);
    }

    [Fact]
    public async Task ScheduledBackup_CleanupKeepsTheRequestedNumberOfVersions_AndReportsFreedSpace()
    {
        await using var fixture = await VaultFixture.CreateAsync();
        using var opened = await VaultFormatV3.OpenAsync(fixture.VaultPath, VaultPassword);
        var vault = opened.Vault;
        vault.VaultFilePath = fixture.VaultPath;
        var backupRoot = fixture.PathFor("scheduled-backups");
        using var service = new VaultService();

        // The backup file name carries a one-second timestamp, so the second
        // copy needs a later second to become a distinct version.
        var first = await service.CreateScheduledBackupAsync(vault, backupRoot, retentionCount: 3);
        Assert.True(first.Success, first.Error);
        await Task.Delay(1100);
        var second = await service.CreateScheduledBackupAsync(vault, backupRoot, retentionCount: 3);
        Assert.True(second.Success, second.Error);

        var before = service.InspectScheduledBackups(vault, backupRoot);
        Assert.Equal(2, before.Count);
        Assert.True(before.TotalSizeBytes > 0);

        var cleanup = service.CleanupScheduledBackups(vault, backupRoot, retainCount: 1);
        Assert.Equal(1, cleanup.DeletedCount);
        Assert.Equal(0, cleanup.FailedCount);
        Assert.True(cleanup.FreedBytes > 0);

        var remaining = Assert.Single(service.ListScheduledBackups(vault, backupRoot));
        Assert.Equal(second.Path, remaining.Path);
        Assert.True(service.DeleteScheduledBackup(vault, backupRoot, remaining.Path));
        Assert.Empty(service.ListScheduledBackups(vault, backupRoot));
    }

    private static async Task AssertRejectsJournalAsync(VaultService service, VaultFixture fixture, VaultFormatV3.OpenedVault opened,
        string journalPath, byte[] bytes)
    {
        try
        {
            await File.WriteAllBytesAsync(journalPath, bytes);
            var exception = await Record.ExceptionAsync(() => VaultDeltaJournal.ReadAsync(journalPath, opened));
            Assert.True(exception is InvalidDataException or EndOfStreamException,
                $"El diario corrupto no fue rechazado como datos no válidos: {exception?.GetType().Name ?? "sin excepción"}.");
            Assert.True(await service.VerifyVaultPasswordAsync(fixture.VaultPath, VaultPassword));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static IEnumerable<int> DistributedOffsets(int length, int count)
    {
        yield return 0;
        for (var index = 1; index < count - 1; index++) yield return (int)((long)index * (length - 1) / (count - 1));
        if (length > 1) yield return length - 1;
    }

    private static IEnumerable<int> DistinctLengths(int length) =>
        new[] { 0, 1, 8, 32, length / 3, length / 2, length - 1 }
            .Where(value => value >= 0 && value < length)
            .Distinct();

    private sealed class VaultFixture : IAsyncDisposable
    {
        private readonly string _root;
        public string VaultPath { get; }
        public string DirectoryPath => _root;

        private VaultFixture(string root, string vaultPath) => (_root, VaultPath) = (root, vaultPath);

        public static async Task<VaultFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "ProtectedApp-Vault-Corruption-" + Guid.NewGuid().ToString("N"));
            var source = Path.Combine(root, "source");
            var path = Path.Combine(root, "vault.pavault");
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "note.txt"), "recovery corpus");
            var payload = RandomNumberGenerator.GetBytes(192 * 1024);
            try { await File.WriteAllBytesAsync(Path.Combine(source, "payload.bin"), payload); }
            finally { CryptographicOperations.ZeroMemory(payload); }
            await VaultFormatV3.WriteNewAsync(new VaultContainer { Id = Guid.NewGuid(), Name = "Corruption corpus" },
                path, VaultPassword, source, createRecoveryBackup: false);
            return new VaultFixture(root, path);
        }

        public string PathFor(string name) => Path.Combine(_root, name);

        public ValueTask DisposeAsync()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
            return ValueTask.CompletedTask;
        }
    }
}
