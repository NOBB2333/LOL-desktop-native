using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LolDesktop.Core.Domain;
using SQLitePCL;

namespace LolDesktop.App;

/// <summary>
/// Extracts and preloads the embedded Windows NativeAOT e_sqlite3.dll into a
/// content-addressed cache directory so LolDesktop.exe runs as a true single file.
/// No-op for Debug/non-AOT builds where the embedded resource is absent.
/// </summary>
internal static class NativeSqliteBootstrap
{
    private const string ResourceName = "LolDesktop.App.Native.e_sqlite3.dll";
    private const string LibraryFileName = "e_sqlite3.dll";

    private static readonly Lock s_gate = new();
    private static bool s_initialized;
    private static nint s_sqliteHandle;

    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (s_gate)
        {
            if (s_initialized)
                return;

            Assembly appAssembly = typeof(NativeSqliteBootstrap).Assembly;
            using Stream? resourceStream = appAssembly.GetManifestResourceStream(ResourceName);
            if (resourceStream is null)
            {
                s_initialized = true;
                return;
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(resourceStream, hash);
            string hash16 = Convert.ToHexStringLower(hash[..8]);
            long expectedLength = resourceStream.CanSeek ? resourceStream.Length : -1L;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();

            string targetDir = Path.Combine(localAppData, DomainConstants.DataDirName, "native", hash16);
            string targetPath = Path.Combine(targetDir, LibraryFileName);

            if (!HasExpectedFile(targetPath, expectedLength))
            {
                ExtractAtomically(appAssembly, resourceStream, targetDir, targetPath, expectedLength);
            }

            nint handle = NativeLibrary.Load(targetPath);
            s_sqliteHandle = handle;

            // Keep the filename literally "e_sqlite3.dll" for PEB lookup and also bind
            // SQLitePCLRaw.provider.e_sqlite3 directly via static type reference (NativeAOT-safe).
            NativeLibrary.SetDllImportResolver(
                typeof(SQLite3Provider_e_sqlite3).Assembly,
                static (libraryName, _, _) =>
                    libraryName.Equals("e_sqlite3", StringComparison.OrdinalIgnoreCase)
                    || libraryName.Equals(LibraryFileName, StringComparison.OrdinalIgnoreCase)
                        ? s_sqliteHandle
                        : nint.Zero);

            s_initialized = true;
        }
    }

    private static void ExtractAtomically(
        Assembly appAssembly,
        Stream resourceStream,
        string targetDir,
        string targetPath,
        long expectedLength)
    {
        Directory.CreateDirectory(targetDir);
        string tmpPath = Path.Combine(targetDir, $"{LibraryFileName}.{Environment.ProcessId}.tmp");
        Stream? reopened = null;

        try
        {
            Stream source;
            if (resourceStream.CanSeek)
            {
                resourceStream.Position = 0;
                source = resourceStream;
            }
            else
            {
                reopened = appAssembly.GetManifestResourceStream(ResourceName)
                    ?? throw new InvalidOperationException($"Embedded native library '{ResourceName}' could not be reopened.");
                source = reopened;
            }

            long writtenBytes;
            using (var output = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(output);
                writtenBytes = output.Length;
            }

            if (expectedLength >= 0 && writtenBytes != expectedLength)
            {
                throw new InvalidDataException(
                    $"Extracted '{LibraryFileName}' size mismatch: expected {expectedLength} bytes, got {writtenBytes} bytes.");
            }

            long finalExpectedLength = expectedLength >= 0 ? expectedLength : writtenBytes;

            if (File.Exists(targetPath) && !HasExpectedFile(targetPath, finalExpectedLength))
            {
                try
                {
                    File.Delete(targetPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another process may have concurrently repaired and loaded targetPath.
                }
            }

            try
            {
                File.Move(tmpPath, targetPath, overwrite: false);
            }
            catch (IOException) when (HasExpectedFile(targetPath, finalExpectedLength))
            {
                // Lost a concurrent first-launch race; winner placed the valid file.
            }
        }
        finally
        {
            reopened?.Dispose();
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort cleanup of PID-scoped temp file.
            }
        }
    }

    private static bool HasExpectedFile(string path, long expectedLength)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            return expectedLength >= 0 ? info.Length == expectedLength : info.Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
