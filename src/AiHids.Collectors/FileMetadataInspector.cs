using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AiHids.Core.Config;
using AiHids.Core.Models;

namespace AiHids.Collectors;

public sealed record FileInspectionResult(
    string? ResolvedPath,
    string? Sha256,
    SignatureInfo? Signature,
    long? FileSize,
    string? FileModifiedAtUtc,
    string? SkipOrErrorReason);

public sealed class FileMetadataInspector
{
    private readonly AiHidsConfig _config;
    private readonly ConcurrentDictionary<string, FileInspectionResult> _cache = new(StringComparer.OrdinalIgnoreCase);

    public FileMetadataInspector(AiHidsConfig config)
    {
        _config = config;
    }

    public FileInspectionResult Inspect(string? rawPath, CancellationToken overallDeadlineToken)
    {
        string? normalized = CommandLineParser.NormalizeWindowsPath(rawPath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new FileInspectionResult(null, null, null, null, null, null);
        }

        if (!IsSafePathToInspect(normalized, _config.AllowNetworkPaths, out string? safetyReason))
        {
            return new FileInspectionResult(
                normalized,
                null,
                new SignatureInfo { Status = "skipped_unsafe_path" },
                null,
                null,
                safetyReason);
        }

        if (overallDeadlineToken.IsCancellationRequested)
        {
            return new FileInspectionResult(
                normalized,
                null,
                new SignatureInfo { Status = "skipped_timeout" },
                null,
                null,
                "collection_deadline_exceeded");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(normalized);
        }
        catch (Exception ex)
        {
            return new FileInspectionResult(normalized, null, new SignatureInfo { Status = "invalid_path" }, null, null, ex.Message);
        }

        if (_cache.TryGetValue(fullPath, out FileInspectionResult? cached))
        {
            return cached;
        }

        FileInspectionResult computed = InspectUncached(fullPath, overallDeadlineToken);
        _cache.TryAdd(fullPath, computed);
        return computed;
    }

    private FileInspectionResult InspectUncached(string fullPath, CancellationToken overallDeadlineToken)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return new FileInspectionResult(fullPath, null, new SignatureInfo { Status = "file_not_found" }, null, null, "file_not_found");
            }

            const FileAttributes cloudPlaceholderMask = (FileAttributes)0x00400000 | (FileAttributes)0x00040000;
            if ((info.Attributes & (FileAttributes.Offline | FileAttributes.Device | cloudPlaceholderMask)) != 0)
            {
                return new FileInspectionResult(fullPath, null, new SignatureInfo { Status = "skipped_offline_or_device" }, null, null, "offline_or_device_attribute");
            }
        }
        catch (Exception ex)
        {
            return new FileInspectionResult(fullPath, null, new SignatureInfo { Status = "access_error" }, null, null, ex.Message);
        }

        long? fileSize = null;
        string? modifiedUtc = null;
        try
        {
            fileSize = info.Length;
            modifiedUtc = info.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ");
        }
        catch
        {
            // Keep null on unreadable metadata.
        }

        string? sha256 = null;
        string? errorReason = null;

        if (_config.HashFiles)
        {
            long maxBytes = (long)_config.MaxHashFileMb * 1024 * 1024;
            if (fileSize.HasValue && fileSize.Value > maxBytes)
            {
                errorReason = $"hash_skipped_size_limit_{_config.MaxHashFileMb}mb";
            }
            else if (overallDeadlineToken.IsCancellationRequested)
            {
                errorReason = "hash_skipped_collection_timeout";
            }
            else
            {
                (sha256, errorReason) = TryComputeSha256WithTimeout(fullPath, _config.PerFileHashTimeoutMs, overallDeadlineToken);
            }
        }

        SignatureInfo? sig = null;
        if (_config.VerifySignatures)
        {
            if (overallDeadlineToken.IsCancellationRequested)
            {
                sig = new SignatureInfo { Status = "skipped_timeout" };
            }
            else
            {
                sig = AuthenticodeVerifier.Verify(fullPath);
            }
        }

        return new FileInspectionResult(fullPath, sha256, sig, fileSize, modifiedUtc, errorReason);
    }

    public static bool IsSafePathToInspect(string path, bool allowNetworkPaths, out string? reason)
    {
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\?\PIPE\", StringComparison.OrdinalIgnoreCase))
        {
            reason = "device_or_pipe_path_blocked";
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            if (!allowNetworkPaths)
            {
                reason = "network_unc_path_blocked";
                return false;
            }
        }

        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                reason = "unrooted_path";
                return false;
            }

            if (!root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Network && !allowNetworkPaths)
                {
                    reason = "mapped_network_drive_blocked";
                    return false;
                }
            }
        }
        catch
        {
            // Let FileInfo validate if DriveInfo cannot resolve exotic local roots.
        }

        reason = null;
        return true;
    }

    private static (string? Sha256, string? Error) TryComputeSha256WithTimeout(
        string filePath,
        int timeoutMs,
        CancellationToken overallDeadlineToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(overallDeadlineToken);
        cts.CancelAfter(timeoutMs);

        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                cts.Token.ThrowIfCancellationRequested();
                hasher.AppendData(buffer, 0, bytesRead);
            }

            byte[] hash = hasher.GetHashAndReset();
            return (Convert.ToHexString(hash).ToLowerInvariant(), null);
        }
        catch (OperationCanceledException)
        {
            return (null, "hash_timeout");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"hash_read_error: {ex.GetType().Name}");
        }
    }
}

public static class AuthenticodeVerifier
{
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x00000010;

    private const uint TRUST_E_NOSIGNATURE = 0x800B0100;
    private const uint TRUST_E_EXPLICIT_DISTRUST = 0x800B0111;
    private const uint TRUST_E_SUBJECT_NOT_TRUSTED = 0x800B0004;
    private const uint CRYPT_E_SECURITY_SETTINGS = 0x80092026;

    public static SignatureInfo Verify(string filePath)
    {
        string? signer = null;
        string? thumbprint = null;
        string? timestamp = null;

        TryReadEmbeddedCertificate(filePath, out signer, out thumbprint, out timestamp);

        uint status = VerifyEmbeddedTrust(filePath);
        if (status == TRUST_E_NOSIGNATURE)
        {
            SignatureInfo? catalogResult = TryVerifyCatalogSignature(filePath);
            if (catalogResult is not null)
            {
                return catalogResult;
            }
        }

        string statusText = status switch
        {
            0 => "valid",
            TRUST_E_NOSIGNATURE => signer is null ? "unsigned" : "invalid",
            TRUST_E_EXPLICIT_DISTRUST => "distrusted",
            TRUST_E_SUBJECT_NOT_TRUSTED => "untrusted",
            CRYPT_E_SECURITY_SETTINGS => "blocked_by_policy",
            _ => $"invalid_0x{status:x8}"
        };

        return new SignatureInfo
        {
            Status = statusText,
            Signer = signer,
            Timestamp = timestamp,
            Thumbprint = thumbprint
        };
    }

    private static void TryReadEmbeddedCertificate(string filePath, out string? signer, out string? thumbprint, out string? timestamp)
    {
        signer = null;
        thumbprint = null;
        timestamp = null;
        try
        {
#pragma warning disable SYSLIB0057
            using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
            using X509Certificate2 cert2 = new(cert);
#pragma warning restore SYSLIB0057
            signer = cert2.Subject;
            thumbprint = cert2.Thumbprint;
            timestamp = cert2.NotBefore.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
        }
        catch
        {
            // No embedded signature certificate.
        }
    }

    private static SignatureInfo? TryVerifyCatalogSignature(string filePath)
    {
        IntPtr catAdmin = IntPtr.Zero;
        IntPtr catInfo = IntPtr.Zero;

        try
        {
            if (!CryptCATAdminAcquireContext2(out catAdmin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0) || catAdmin == IntPtr.Zero)
            {
                return null;
            }

            byte[]? hash;
            using (FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                uint hashSize = 0;
                CryptCATAdminCalcHashFromFileHandle2(catAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashSize, null, 0);
                if (hashSize == 0)
                {
                    return null;
                }

                hash = new byte[hashSize];
                if (!CryptCATAdminCalcHashFromFileHandle2(catAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashSize, hash, 0))
                {
                    return null;
                }
            }

            IntPtr prevCat = IntPtr.Zero;
            catInfo = CryptCATAdminEnumCatalogFromHash(catAdmin, hash, (uint)hash.Length, 0, ref prevCat);
            if (catInfo == IntPtr.Zero)
            {
                return null;
            }

            var catalogInfo = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>() };
            if (!CryptCATCatalogInfoFromContext(catInfo, ref catalogInfo, 0) || string.IsNullOrWhiteSpace(catalogInfo.wszCatalogFile))
            {
                return null;
            }

            uint catStatus = VerifyEmbeddedTrust(catalogInfo.wszCatalogFile);
            TryReadEmbeddedCertificate(catalogInfo.wszCatalogFile, out string? signer, out string? thumbprint, out string? timestamp);

            return new SignatureInfo
            {
                Status = catStatus == 0 ? "valid_catalog" : $"invalid_catalog_0x{catStatus:x8}",
                Signer = signer,
                Timestamp = timestamp,
                Thumbprint = thumbprint
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            if (catInfo != IntPtr.Zero && catAdmin != IntPtr.Zero)
            {
                CryptCATAdminReleaseCatalogContext(catAdmin, catInfo, 0);
            }

            if (catAdmin != IntPtr.Zero)
            {
                CryptCATAdminReleaseContext(catAdmin, 0);
            }
        }
    }

    private static uint VerifyEmbeddedTrust(string filePath)
    {
        IntPtr fileInfoPtr = IntPtr.Zero;
        IntPtr trustDataPtr = IntPtr.Zero;

        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = Marshal.StringToCoTaskMemUni(filePath),
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            try
            {
                fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

                var trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = WTD_REVOKE_NONE,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = fileInfoPtr,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = IntPtr.Zero,
                    dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero
                };

                trustDataPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_DATA>());
                Marshal.StructureToPtr(trustData, trustDataPtr, false);

                Guid action = WintrustActionGenericVerifyV2;
                uint result = WinVerifyTrust(IntPtr.Zero, ref action, trustDataPtr);

                // Close WVT state handle cleanly.
                WINTRUST_DATA closeData = Marshal.PtrToStructure<WINTRUST_DATA>(trustDataPtr);
                closeData.dwStateAction = WTD_STATEACTION_CLOSE;
                Marshal.StructureToPtr(closeData, trustDataPtr, false);
                WinVerifyTrust(IntPtr.Zero, ref action, trustDataPtr);

                return result;
            }
            finally
            {
                if (fileInfo.pcwszFilePath != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(fileInfo.pcwszFilePath);
                }
            }
        }
        catch
        {
            return 0xFFFFFFFF;
        }
        finally
        {
            if (trustDataPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(trustDataPtr);
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, IntPtr pWVTData);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptCATAdminAcquireContext2(
        out IntPtr phCatAdmin,
        IntPtr pgSubsystem,
        string pwszHashAlgorithm,
        IntPtr pStrongHashPolicy,
        uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(
        IntPtr hCatAdmin,
        IntPtr hFile,
        ref uint pcbHash,
        byte[]? pbHash,
        uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(
        IntPtr hCatAdmin,
        byte[] pbHash,
        uint cbHash,
        uint dwFlags,
        ref IntPtr phPrevCatInfo);

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptCATCatalogInfoFromContext(
        IntPtr hCatInfo,
        ref CATALOG_INFO psCatInfo,
        uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string wszCatalogFile;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
