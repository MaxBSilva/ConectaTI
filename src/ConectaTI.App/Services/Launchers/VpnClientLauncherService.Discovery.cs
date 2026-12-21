using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace ConectaTI.App.Services.Launchers;

public sealed partial class VpnClientLauncherService
{
    private static readonly string[] UninstallSubKeyPaths =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
    ];

    private static readonly string[] UninstallSearchSubdirs = ["bin", "UI", "GUI", "x64", "Client"];

    private static KnownVpnVendor? FindVendorByText(string compactNormalizedText)
    {
        if (string.IsNullOrEmpty(compactNormalizedText))
            return null;

        foreach (var vendor in KnownVendors)
        {
            foreach (var kw in vendor.Keywords)
            {
                if (compactNormalizedText.Contains(kw, StringComparison.Ordinal))
                    return vendor;
            }
        }

        return null;
    }

    private string? TryLocateVendorExecutableOrShortcut(KnownVpnVendor vendor)
    {
        // 1. Verifica primeiro os caminhos padrão de instalação (garante pegar sempre o Console/GUI real e nunca um daemon de bandeja)
        foreach (var root in GetProgramRoots())
        {
            foreach (var rel in vendor.RelativeCandidatePaths)
            {
                var normalizedRel = rel.Replace('\\', Path.DirectorySeparatorChar);
                var candidate = Path.Combine(root, normalizedRel);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        if (_customProgramRoots is null)
        {
            // 2. Processo gráfico já em execução (WindowProcessNames — ignora serviços de bandeja)
            foreach (var procName in vendor.WindowProcessNames)
            {
                var runningPath = TryGetRunningProcessPath(procName);
                if (!string.IsNullOrWhiteSpace(runningPath) && File.Exists(runningPath))
                    return runningPath;
            }

            // 3. Registro App Paths e variável PATH
            var exeNames = vendor.RelativeCandidatePaths
                .Select(rel => Path.GetFileName(rel.Replace('\\', Path.DirectorySeparatorChar)))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var exeName in exeNames)
            {
                var fromRegOrPath = TryFindInAppPathsOrSystemPath(exeName);
                if (!string.IsNullOrWhiteSpace(fromRegOrPath))
                    return fromRegOrPath;
            }

            // 4. Registro Uninstall do Windows (cobre instalações em pastas personalizadas)
            var uninstallPatterns = BuildVendorUninstallPatterns(vendor);
            var fromUninstall = TryFindInUninstallRegistry(uninstallPatterns, exeNames);
            if (!string.IsNullOrWhiteSpace(fromUninstall))
                return fromUninstall;
        }

        // 5. Atalhos (.lnk) no Menu Iniciar e Área de Trabalho (resolvendo o .exe alvo real quando for um Shell Link válido)
        foreach (var pattern in vendor.StartMenuPatterns)
        {
            var shortcut = FindStartMenuOrDesktopShortcut(pattern);
            if (!string.IsNullOrWhiteSpace(shortcut))
                return TryResolveShortcutTarget(shortcut) ?? shortcut;
        }

        return null;
    }

    private string? TrySearchGenericApp(string rawApp)
    {
        var token = rawApp.Trim().Trim('"');
        var exeCandidate = token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? token : token + ".exe";

        if (_customProgramRoots is null)
        {
            var fromRegOrPath = TryFindInAppPathsOrSystemPath(exeCandidate);
            if (!string.IsNullOrWhiteSpace(fromRegOrPath))
                return fromRegOrPath;

            var fromUninstall = TryFindInUninstallRegistry([token], [exeCandidate]);
            if (!string.IsNullOrWhiteSpace(fromUninstall))
                return fromUninstall;
        }

        var shortcut = FindStartMenuOrDesktopShortcut(token);
        if (!string.IsNullOrWhiteSpace(shortcut))
            return TryResolveShortcutTarget(shortcut) ?? shortcut;

        return null;
    }

    private static string[] BuildVendorUninstallPatterns(KnownVpnVendor vendor)
    {
        var list = new List<string>();
        void Add(string? val)
        {
            if (!string.IsNullOrWhiteSpace(val) && !list.Contains(val, StringComparer.OrdinalIgnoreCase))
                list.Add(val);
        }

        if (vendor.UninstallPatterns is not null)
        {
            foreach (var p in vendor.UninstallPatterns)
                Add(p);
        }

        foreach (var p in vendor.StartMenuPatterns)
            Add(p);

        Add(vendor.DisplayName);
        return list.ToArray();
    }

    private static string? TryFindInUninstallRegistry(IReadOnlyList<string> displayNamePatterns, IReadOnlyList<string> expectedExeNames)
    {
        var normalizedPatterns = displayNamePatterns
            .Select(CompactNormalize)
            .Where(p => p.Length >= 3)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (normalizedPatterns.Length == 0)
            return null;

        var sources = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, UninstallSubKeyPaths[0]),
            (Registry.LocalMachine, UninstallSubKeyPaths[1]),
            (Registry.CurrentUser, UninstallSubKeyPaths[0])
        };

        foreach (var (hive, subKeyPath) in sources)
        {
            try
            {
                using var rootKey = hive.OpenSubKey(subKeyPath, writable: false);
                if (rootKey is null)
                    continue;

                foreach (var entryName in rootKey.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = rootKey.OpenSubKey(entryName, writable: false);
                        if (appKey is null)
                            continue;

                        var displayName = appKey.GetValue("DisplayName") as string;
                        var normDisplay = CompactNormalize(displayName);
                        if (normDisplay.Length == 0)
                            continue;

                        if (!normalizedPatterns.Any(p => normDisplay.Contains(p, StringComparison.Ordinal)))
                            continue;

                        var installLocation = (appKey.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(installLocation))
                        {
                            var expandedDir = Environment.ExpandEnvironmentVariables(installLocation);
                            var fromInstallDir = TryFindExpectedExeInDirectory(expandedDir, expectedExeNames);
                            if (!string.IsNullOrWhiteSpace(fromInstallDir))
                                return fromInstallDir;
                        }

                        var displayIcon = appKey.GetValue("DisplayIcon") as string;
                        var fromIcon = TryExtractSafeExeFromDisplayIcon(displayIcon);
                        if (!string.IsNullOrWhiteSpace(fromIcon))
                            return fromIcon;
                    }
                    catch { }
                }
            }
            catch { }
        }

        return null;
    }

    private static string? TryFindExpectedExeInDirectory(string directory, IReadOnlyList<string> expectedExeNames)
    {
        if (!Directory.Exists(directory) || expectedExeNames.Count == 0)
            return null;

        foreach (var exeName in expectedExeNames)
        {
            var direct = Path.Combine(directory, exeName);
            if (IsSafeExecutableCandidate(direct))
                return direct;

            foreach (var sub in UninstallSearchSubdirs)
            {
                var nested = Path.Combine(directory, sub, exeName);
                if (IsSafeExecutableCandidate(nested))
                    return nested;
            }
        }

        foreach (var exePath in EnumerateFilesBounded(directory, "*.exe", maxDepth: 2))
        {
            var fileName = Path.GetFileName(exePath);
            if (expectedExeNames.Any(n => n.Equals(fileName, StringComparison.OrdinalIgnoreCase)) &&
                IsSafeExecutableCandidate(exePath))
            {
                return exePath;
            }
        }

        return null;
    }

    private static string? TryExtractSafeExeFromDisplayIcon(string? rawDisplayIcon)
    {
        if (string.IsNullOrWhiteSpace(rawDisplayIcon))
            return null;

        var cleaned = rawDisplayIcon.Trim();
        if (cleaned.StartsWith('"'))
        {
            var closingQuote = cleaned.IndexOf('"', 1);
            if (closingQuote > 1)
                cleaned = cleaned[1..closingQuote];
        }
        else
        {
            var commaIdx = cleaned.LastIndexOf(',');
            if (commaIdx > 0)
                cleaned = cleaned[..commaIdx];
        }

        cleaned = Environment.ExpandEnvironmentVariables(cleaned.Trim().Trim('"'));
        return IsSafeExecutableCandidate(cleaned) ? cleaned : null;
    }

    private static bool IsSafeExecutableCandidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!File.Exists(path))
            return false;

        var fileName = Path.GetFileName(path);
        if (IgnoredBackgroundOrInstallerExes.Contains(fileName))
            return false;

        if (fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("setup", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolve o executável alvo de um atalho Windows (.lnk) real lendo o cabeçalho e a seção LinkInfo
    /// do formato MS-SHLLINK em C# gerenciado (sem COM/interop frágil). Retorna null para arquivos sintéticos ou inválidos.
    /// </summary>
    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(lnkPath) || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(lnkPath))
                return null;

            var info = new FileInfo(lnkPath);
            if (info.Length < 76 || info.Length > 256 * 1024)
                return null;

            var bytes = File.ReadAllBytes(lnkPath);
            // Assinatura obrigatória ShellLinkHeader: HeaderSize == 0x0000004C
            if (BitConverter.ToUInt32(bytes, 0) != 0x0000004Cu)
                return null;

            var linkFlags = BitConverter.ToUInt32(bytes, 0x14);
            var hasLinkTargetIdList = (linkFlags & 0x01u) != 0;
            var hasLinkInfo = (linkFlags & 0x02u) != 0;
            if (!hasLinkInfo)
                return null;

            var offset = 76;
            if (hasLinkTargetIdList)
            {
                if (offset + 2 > bytes.Length)
                    return null;
                var idListSize = BitConverter.ToUInt16(bytes, offset);
                offset += 2 + idListSize;
            }

            if (offset + 28 > bytes.Length)
                return null;

            var linkInfoSize = (int)BitConverter.ToUInt32(bytes, offset);
            var linkInfoHeaderSize = (int)BitConverter.ToUInt32(bytes, offset + 4);
            var linkInfoFlags = BitConverter.ToUInt32(bytes, offset + 8);
            if (linkInfoSize < 28 || offset + linkInfoSize > bytes.Length)
                return null;

            // VolumeIDAndLocalBasePath == 0x01
            if ((linkInfoFlags & 0x01u) == 0)
                return null;

            string basePath;
            string suffix = string.Empty;
            if (linkInfoHeaderSize >= 0x24 && offset + 36 <= bytes.Length)
            {
                var unicodeBaseOffset = (int)BitConverter.ToUInt32(bytes, offset + 28);
                var unicodeSuffixOffset = (int)BitConverter.ToUInt32(bytes, offset + 32);
                basePath = ReadNullTerminatedUtf16(bytes, offset + unicodeBaseOffset, offset + linkInfoSize);
                if (unicodeSuffixOffset > 0)
                    suffix = ReadNullTerminatedUtf16(bytes, offset + unicodeSuffixOffset, offset + linkInfoSize);
            }
            else
            {
                var ansiBaseOffset = (int)BitConverter.ToUInt32(bytes, offset + 16);
                var ansiSuffixOffset = (int)BitConverter.ToUInt32(bytes, offset + 24);
                basePath = ReadNullTerminatedLatin1(bytes, offset + ansiBaseOffset, offset + linkInfoSize);
                if (ansiSuffixOffset > 0)
                    suffix = ReadNullTerminatedLatin1(bytes, offset + ansiSuffixOffset, offset + linkInfoSize);
            }

            if (string.IsNullOrWhiteSpace(basePath))
                return null;

            var combined = string.IsNullOrWhiteSpace(suffix) ? basePath : basePath + suffix;
            return IsSafeExecutableCandidate(combined) ? combined : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadNullTerminatedLatin1(byte[] buffer, int start, int limit)
    {
        if (start < 0 || start >= limit || limit > buffer.Length)
            return string.Empty;

        var end = start;
        while (end < limit && buffer[end] != 0)
            end++;

        return end > start ? Encoding.Latin1.GetString(buffer, start, end - start) : string.Empty;
    }

    private static string ReadNullTerminatedUtf16(byte[] buffer, int start, int limit)
    {
        if (start < 0 || start + 1 >= limit || limit > buffer.Length)
            return string.Empty;

        var end = start;
        while (end + 1 < limit && (buffer[end] != 0 || buffer[end + 1] != 0))
            end += 2;

        return end > start ? Encoding.Unicode.GetString(buffer, start, end - start) : string.Empty;
    }

    private string? FindSpecificExecutableAmongVendors(string targetExeName)
    {
        foreach (var root in GetProgramRoots())
        {
            foreach (var vendor in KnownVendors)
            {
                foreach (var rel in vendor.RelativeCandidatePaths)
                {
                    if (!Path.GetFileName(rel.Replace('\\', Path.DirectorySeparatorChar))
                            .Equals(targetExeName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var candidate = Path.Combine(root, rel.Replace('\\', Path.DirectorySeparatorChar));
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
        }

        if (_customProgramRoots is null)
        {
            var running = TryGetRunningProcessPath(Path.GetFileNameWithoutExtension(targetExeName));
            if (!string.IsNullOrWhiteSpace(running) && File.Exists(running))
                return running;

            return TryFindInAppPathsOrSystemPath(targetExeName);
        }

        return null;
    }

    private static string? TryFindCiscoVpnCli(string locatedCiscoPath)
    {
        if (Path.GetFileName(locatedCiscoPath).Equals("vpncli.exe", StringComparison.OrdinalIgnoreCase))
            return locatedCiscoPath;

        var dir = Path.GetDirectoryName(locatedCiscoPath);
        if (string.IsNullOrWhiteSpace(dir))
            return null;

        // Em Cisco AnyConnect: mesma pasta do vpnui.exe. Em Cisco Secure Client: pasta pai de UI\csc_ui.exe
        var directSibling = Path.Combine(dir, "vpncli.exe");
        if (File.Exists(directSibling))
            return directSibling;

        var parentDir = Directory.GetParent(dir)?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            var parentCli = Path.Combine(parentDir, "vpncli.exe");
            if (File.Exists(parentCli))
                return parentCli;
        }

        return null;
    }

    private string? FindSystemOrRootExecutable(string exeName)
    {
        foreach (var root in GetProgramRoots())
        {
            var customSys = Path.Combine(root, exeName);
            if (File.Exists(customSys))
                return customSys;
        }

        if (_customProgramRoots is null)
        {
            var sysDir = Environment.SystemDirectory;
            if (!string.IsNullOrWhiteSpace(sysDir))
            {
                var candidate = Path.Combine(sysDir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? TryResolveExplicitOvpnFilePath(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return null;

        var trimmed = rawValue.Trim().Trim('"');
        if (!trimmed.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase))
            return null;

        var expanded = Environment.ExpandEnvironmentVariables(trimmed);
        return File.Exists(expanded) ? expanded : null;
    }

    private IReadOnlyList<string> GetProgramRoots()
    {
        if (_customProgramRoots is not null)
            return _customProgramRoots;

        var roots = new List<string>(8);
        void AddIfNotEmpty(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
                roots.Add(path);
        }

        AddIfNotEmpty(Environment.GetEnvironmentVariable("ProgramW6432"));
        AddIfNotEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddIfNotEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddIfNotEmpty(@"C:\Program Files");
        AddIfNotEmpty(@"C:\Program Files (x86)");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            AddIfNotEmpty(Path.Combine(localAppData, "Programs"));
            AddIfNotEmpty(localAppData);
        }

        AddIfNotEmpty(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        return roots;
    }

    private IReadOnlyList<string> GetStartMenuRoots()
    {
        if (_customStartMenuRoots is not null)
            return _customStartMenuRoots;

        var roots = new List<string>(2);
        void AddIfExists(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                roots.Add(path);
        }

        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        return roots;
    }

    private IReadOnlyList<string> GetDesktopRoots()
    {
        // Quando testes isolam raízes de Menu Iniciar, não vaza atalhos reais da Área de Trabalho
        if (_customStartMenuRoots is not null)
            return Array.Empty<string>();

        var roots = new List<string>(2);
        void AddIfExists(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
                roots.Add(path);
        }

        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        return roots;
    }

    private string? FindStartMenuOrDesktopShortcut(string keyword)
    {
        var normKeyword = CompactNormalize(keyword);
        if (normKeyword.Length < 3)
            return null;

        var startMenuHit = FindShortcutInRoots(GetStartMenuRoots(), normKeyword, maxDepth: 3);
        if (!string.IsNullOrWhiteSpace(startMenuHit))
            return startMenuHit;

        return FindShortcutInRoots(GetDesktopRoots(), normKeyword, maxDepth: 1);
    }

    private static string? FindShortcutInRoots(IReadOnlyList<string> roots, string normKeyword, int maxDepth)
    {
        foreach (var root in roots)
        {
            try
            {
                foreach (var lnk in EnumerateFilesBounded(root, "*.lnk", maxDepth))
                {
                    var nameNorm = CompactNormalize(Path.GetFileNameWithoutExtension(lnk));
                    if (nameNorm.Contains("uninstall", StringComparison.Ordinal) ||
                        nameNorm.Contains("desinstalar", StringComparison.Ordinal) ||
                        nameNorm.Contains("readme", StringComparison.Ordinal) ||
                        nameNorm.Contains("help", StringComparison.Ordinal) ||
                        nameNorm.Contains("manual", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (nameNorm.Contains(normKeyword, StringComparison.Ordinal))
                        return lnk;
                }
            }
            catch { }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateFilesBounded(string directory, string pattern, int maxDepth)
    {
        if (maxDepth < 0 || !Directory.Exists(directory))
            yield break;

        string[] files = [];
        try { files = Directory.GetFiles(directory, pattern); } catch { }
        foreach (var f in files)
            yield return f;

        if (maxDepth == 0)
            yield break;

        string[] subdirs = [];
        try { subdirs = Directory.GetDirectories(directory); } catch { }
        foreach (var sub in subdirs)
        {
            foreach (var nested in EnumerateFilesBounded(sub, pattern, maxDepth - 1))
                yield return nested;
        }
    }

    private static string? TryFindInAppPathsOrSystemPath(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName) || exeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}", writable: false);
                var val = (key?.GetValue(null) as string)?.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(val))
                {
                    var expanded = Environment.ExpandEnvironmentVariables(val);
                    if (File.Exists(expanded))
                        return expanded;
                }
            }
            catch { }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    private bool IsProcessCurrentlyRunning(string processName)
    {
        if (_customIsProcessRunning is not null)
            return _customIsProcessRunning(processName);

        if (_customStarter is not null)
            return false;

        try
        {
            var running = Process.GetProcessesByName(processName);
            var anyAlive = false;
            foreach (var p in running)
            {
                try { if (!p.HasExited) anyAlive = true; } catch { }
                finally { p.Dispose(); }
            }
            return anyAlive;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetRunningProcessPath(string processName)
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName(processName))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        var fileName = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(fileName))
                            return fileName;
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        return null;
    }
}
