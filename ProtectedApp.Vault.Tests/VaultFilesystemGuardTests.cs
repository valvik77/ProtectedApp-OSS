using DokanNet;
using ProtectedApp.Models;
using ProtectedApp.Services;
using Xunit;

namespace ProtectedApp.Vault.Tests;

public sealed class VaultFilesystemGuardTests
{
    [Fact]
    public async Task MoveFile_RejectsAMissingParentADirectoryCycleAndANonEmptyReplacement()
    {
        await WithVaultAsync(overlay =>
        {
            var directory = Info(isDirectory: true);
            Assert.Equal(NtStatus.Success, overlay.CreateFile(@"\docs", DokanNet.FileAccess.WriteData,
                FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Directory, directory));
            Assert.Equal(NtStatus.Success, overlay.CreateFile(@"\docs\nested", DokanNet.FileAccess.WriteData,
                FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Directory, Info(isDirectory: true)));
            Assert.Equal(NtStatus.ObjectNameInvalid, overlay.MoveFile(@"\docs", @"\docs\nested\moved", true, Info()));

            Assert.Equal(NtStatus.ObjectPathNotFound, overlay.MoveFile(@"\notes.txt", @"\missing\notes.txt", false, Info()));

            Assert.Equal(NtStatus.Success, overlay.CreateFile(@"\other", DokanNet.FileAccess.WriteData,
                FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Directory, Info(isDirectory: true)));
            Assert.Equal(NtStatus.DirectoryNotEmpty, overlay.MoveFile(@"\other", @"\docs", true, Info()));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Writes_StopWhenTheVaultTotalReachesOneGigabyte()
    {
        await WithVaultAsync(overlay =>
        {
            Assert.Equal(NtStatus.Success, overlay.CreateFile(@"\a.txt", DokanNet.FileAccess.WriteData,
                FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, Info()));
            Assert.Equal(NtStatus.Success, overlay.CreateFile(@"\b.txt", DokanNet.FileAccess.WriteData,
                FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, Info()));
            // One file may be 1 GB only when the vault has nothing else in it.
            // notes.txt is already stored, so this allocation has to be refused
            // even though it does not exceed the per-file ceiling on its own.
            Assert.Equal(NtStatus.DiskFull, overlay.SetEndOfFile(@"\a.txt", 1024L * 1024 * 1024, Info()));
            Assert.Equal(NtStatus.Success, overlay.WriteFile(@"\b.txt", [1], out var written, 0, Info()));
            Assert.Equal(1, written);
            Assert.Equal(NtStatus.Success, overlay.SetFileAttributes(@"\notes.txt", FileAttributes.Normal, Info()));
            return Task.CompletedTask;
        });
    }

    private static IDokanFileInfo Info(bool isDirectory = false) => new TestFileInfo { IsDirectory = isDirectory };

    private static async Task WithVaultAsync(Func<VaultReadWriteFileSystem, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp-FsGuard-" + Guid.NewGuid().ToString("N"));
        var sourceRoot = Path.Combine(root, "source");
        var vaultPath = Path.Combine(root, "test.pavault");
        Directory.CreateDirectory(sourceRoot);
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "notes.txt"), "recoverable content");
        var vault = new VaultContainer { Id = Guid.NewGuid(), Name = "Guard", AutoLockMinutes = 5 };
        try
        {
            await VaultFormatV3.WriteNewAsync(vault, vaultPath, "ProtectedApp-Fs-Guard", sourceRoot,
                createRecoveryBackup: false);
            using var opened = await VaultFormatV3.OpenAsync(vaultPath, "ProtectedApp-Fs-Guard");
            using var overlay = new VaultReadWriteFileSystem(opened);
            await body(overlay);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class TestFileInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeleteOnClose { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId => 0;
        public bool SynchronousIo { get; set; }
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() =>
            System.Security.Principal.WindowsIdentity.GetCurrent();
        public bool TryResetTimeout(int milliseconds) => true;
    }
}
