using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ConectaTI.App.Models;
using Microsoft.Win32;

namespace ConectaTI.App.Services.Launchers;

public sealed partial class VpnClientLauncherService
{
    public static string CompactNormalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    public static string ExtractProfileStem(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var raw = value.Trim();
        if (raw.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^5];

        var decomposed = raw.Normalize(NormalizationForm.FormD);
        var tokens = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length == 0) return;
            var word = current.ToString();
            current.Clear();
            if (!ProfileNoiseTokens.Contains(word))
                tokens.Add(word);
        }

        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
                current.Append(char.ToLowerInvariant(ch));
            else
                Flush();
        }
        Flush();

        return tokens.Count > 0 ? string.Concat(tokens) : string.Empty;
    }

    public static string? TryExtractRemoteServerFromOvpnFile(string ovpnFilePath)
    {
        if (string.IsNullOrWhiteSpace(ovpnFilePath) || !File.Exists(ovpnFilePath))
            return null;

        try
        {
            foreach (var rawLine in File.ReadLines(ovpnFilePath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                if (line.StartsWith("remote ", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("remote\t", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port > 0)
                        return $"{parts[1]}:{port}";
                    if (parts.Length >= 2)
                        return parts[1];
                }
            }
        }
        catch { }

        return null;
    }

    public IReadOnlyList<DiscoveredVpnProfile> DiscoverInstalledVpnProfiles()
    {
        var discovered = new List<DiscoveredVpnProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddProfile(DiscoveredVpnProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.ProfileName))
                return;
            var key = $"{profile.SuggestedApp}|{profile.ProfileName.Trim()}";
            if (seen.Add(key))
                discovered.Add(profile);
        }

        if (_customDiscoveredProfiles is not null)
        {
            foreach (var custom in _customDiscoveredProfiles)
                AddProfile(custom);
        }

        // 1. Perfis .ovpn (OpenVPN GUI)
        var openVpnVendor = KnownVendors.FirstOrDefault(v => v.DisplayName == "OpenVPN GUI");
        var openVpnExe = openVpnVendor is not null ? TryLocateVendorExecutableOrShortcut(openVpnVendor) : null;
        foreach (var ovpnFile in EnumerateOpenVpnProfileFiles(openVpnExe))
        {
            var baseName = Path.GetFileNameWithoutExtension(ovpnFile);
            var remote = TryExtractRemoteServerFromOvpnFile(ovpnFile);
            AddProfile(new DiscoveredVpnProfile(baseName, "OpenVPN GUI", remote, ovpnFile));
        }

        // 2. Perfis de VPN nativa do Windows (rasphone.pbk)
        foreach (var (entryName, phoneNumber) in ReadRasPhonebookEntries())
        {
            AddProfile(new DiscoveredVpnProfile(entryName, "VPN do Windows", phoneNumber));
        }

        // 3. Perfis do OpenVPN Connect (disco direto: config.json / profiles\*.ovpn + CLI opcional)
        if (_customOpenVpnConnectDataRoots is not null || (_customProgramRoots is null && _customDiscoveredProfiles is null))
        {
            DiscoverOpenVpnConnectProfiles(AddProfile);
        }

        // 4. Perfis do DrayTek Smart VPN Client (profiles.cfg + Registro HKCU sem ler senhas)
        if (_customDrayTekConfigRoots is not null || (_customProgramRoots is null && _customDiscoveredProfiles is null))
        {
            DiscoverDrayTekProfiles(AddProfile);
        }

        // 5. Perfis do Registro e XML de clientes instalados no Windows (FortiClient SSL+IPsec, OpenConnect, Cisco)
        if (_customProgramRoots is null && _customDiscoveredProfiles is null)
        {
            DiscoverFortiClientRegistryProfiles(AddProfile);
            DiscoverOpenConnectRegistryProfiles(AddProfile);
            DiscoverCiscoXmlProfiles(AddProfile);
        }

        return discovered
            .OrderBy(p => p.ProfileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.SuggestedApp, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<string> BuildProfileCandidates(ConnectionEntry entry, string? resolvedProfileName)
    {
        var list = new List<string>(4);
        void AddIfNotEmpty(string? val)
        {
            if (string.IsNullOrWhiteSpace(val))
                return;
            var trimmed = val.Trim();
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }

        AddIfNotEmpty(resolvedProfileName);
        AddIfNotEmpty(entry.VpnName);
        AddIfNotEmpty(entry.ClientName);
        AddIfNotEmpty(entry.Name);
        return list;
    }

    /// <summary>
    /// Localiza automaticamente o perfil configurado no cliente VPN cruzando:
    /// 1) VpnName (exato, normalizado ou radical), 2) VpnServer (gateway), 3) ClientName / Name,
    /// e 4) Usuário configurado (VpnUsername ou Username do acesso) para desempatar ou corresponder quando único.
    /// Quando VpnName é um rótulo genérico que não bate com nenhum perfil daquele cliente, continua tentando VpnServer/ClientName/Username.
    /// </summary>
    public string? TryResolveConfiguredProfileName(
        ConnectionEntry entry,
        string? vendorDisplayName = null,
        IReadOnlyList<DiscoveredVpnProfile>? precomputedProfiles = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var allProfiles = precomputedProfiles ?? DiscoverInstalledVpnProfiles();
        var rawVpnName = (entry.VpnName ?? string.Empty).Trim();
        if (allProfiles.Count == 0)
            return string.IsNullOrWhiteSpace(rawVpnName) ? null : rawVpnName;

        var vendorNorm = CompactNormalize(vendorDisplayName);
        var pool = string.IsNullOrEmpty(vendorNorm)
            ? allProfiles.ToList()
            : allProfiles.Where(p => VendorNamesCompatible(CompactNormalize(p.SuggestedApp), vendorNorm)).ToList();

        if (pool.Count == 0)
            return string.IsNullOrWhiteSpace(rawVpnName) ? null : rawVpnName;

        var candidateUser = !string.IsNullOrWhiteSpace(entry.VpnUsername)
            ? ExtractBareUsername(entry.VpnUsername)
            : ExtractBareUsername(entry.Username);

        string? Disambiguate(List<DiscoveredVpnProfile> matches)
        {
            if (matches.Count == 1)
                return matches[0].ProfileName;

            if (matches.Count > 1 && !string.IsNullOrEmpty(candidateUser))
            {
                var byUser = matches
                    .Where(m => BareUsernamesEqual(m.ConfiguredUsername, candidateUser))
                    .ToList();
                if (byUser.Count == 1)
                    return byUser[0].ProfileName;
            }

            return null;
        }

        // 1. VpnName explícito (se não bater com nenhum perfil do cliente, continua para VpnServer/ClientName/Username)
        if (!string.IsNullOrWhiteSpace(rawVpnName))
        {
            var exact = pool.FirstOrDefault(p => p.ProfileName.Equals(rawVpnName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact.ProfileName;

            var normTarget = CompactNormalize(rawVpnName);
            if (normTarget.Length > 0)
            {
                var compactMatches = pool.Where(p => CompactNormalize(p.ProfileName).Equals(normTarget, StringComparison.Ordinal)).ToList();
                var resolvedCompact = Disambiguate(compactMatches);
                if (!string.IsNullOrWhiteSpace(resolvedCompact))
                    return resolvedCompact;
            }

            var targetStem = ExtractProfileStem(rawVpnName);
            if (targetStem.Length >= 3)
            {
                var stemMatches = pool.Where(p => ExtractProfileStem(p.ProfileName).Equals(targetStem, StringComparison.Ordinal)).ToList();
                var resolvedStem = Disambiguate(stemMatches);
                if (!string.IsNullOrWhiteSpace(resolvedStem))
                    return resolvedStem;
            }
        }

        // 2. Servidor / Gateway da VPN (VpnServer)
        var targetHost = ExtractHostWithoutPort(entry.VpnServer);
        if (!string.IsNullOrEmpty(targetHost))
        {
            var serverMatches = pool
                .Where(p => string.Equals(ExtractHostWithoutPort(p.SuggestedServer), targetHost, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var resolvedByServer = Disambiguate(serverMatches);
            if (!string.IsNullOrWhiteSpace(resolvedByServer))
                return resolvedByServer;
        }

        // 3. Nome do Cliente ou Nome do Acesso (ex.: cliente "Elis" encontra túnel "Elis")
        foreach (var label in new[] { entry.ClientName, entry.Name })
        {
            if (string.IsNullOrWhiteSpace(label))
                continue;

            var exactByLabel = pool.Where(p => p.ProfileName.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            var resolvedExact = Disambiguate(exactByLabel);
            if (!string.IsNullOrWhiteSpace(resolvedExact))
                return resolvedExact;

            var stem = ExtractProfileStem(label);
            if (stem.Length >= 3)
            {
                var stemMatches = pool.Where(p => ExtractProfileStem(p.ProfileName).Equals(stem, StringComparison.Ordinal)).ToList();
                var resolvedStem = Disambiguate(stemMatches);
                if (!string.IsNullOrWhiteSpace(resolvedStem))
                    return resolvedStem;
            }
        }

        // 4. Usuário configurado na VPN / acesso (somente quando aponta para um único perfil inequívoco naquele cliente VPN)
        if (!string.IsNullOrEmpty(candidateUser))
        {
            var userMatches = pool
                .Where(p => BareUsernamesEqual(p.ConfiguredUsername, candidateUser))
                .ToList();
            if (userMatches.Count == 1)
                return userMatches[0].ProfileName;
        }

        return string.IsNullOrWhiteSpace(rawVpnName) ? null : rawVpnName;
    }

    private static bool VendorNamesCompatible(string profileVendorNorm, string targetVendorNorm)
    {
        if (profileVendorNorm.Equals(targetVendorNorm, StringComparison.Ordinal))
            return true;

        if (profileVendorNorm.Contains("openvpnconnect", StringComparison.Ordinal) ||
            targetVendorNorm.Contains("openvpnconnect", StringComparison.Ordinal))
        {
            return profileVendorNorm.Contains("openvpnconnect", StringComparison.Ordinal) &&
                   targetVendorNorm.Contains("openvpnconnect", StringComparison.Ordinal);
        }

        if (profileVendorNorm.Contains("cisco", StringComparison.Ordinal) && targetVendorNorm.Contains("cisco", StringComparison.Ordinal))
            return true;

        if (profileVendorNorm.Contains("forti", StringComparison.Ordinal) && targetVendorNorm.Contains("forti", StringComparison.Ordinal))
            return true;

        if ((profileVendorNorm.Contains("draytek", StringComparison.Ordinal) || profileVendorNorm.Contains("smartvpn", StringComparison.Ordinal)) &&
            (targetVendorNorm.Contains("draytek", StringComparison.Ordinal) || targetVendorNorm.Contains("smartvpn", StringComparison.Ordinal)))
            return true;

        if (profileVendorNorm.Contains("openconnect", StringComparison.Ordinal) && targetVendorNorm.Contains("openconnect", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static string ExtractBareUsername(string? rawUser)
    {
        if (string.IsNullOrWhiteSpace(rawUser))
            return string.Empty;

        var trimmed = rawUser.Trim();
        var slashIdx = trimmed.LastIndexOf('\\');
        if (slashIdx >= 0 && slashIdx + 1 < trimmed.Length)
            trimmed = trimmed[(slashIdx + 1)..];

        var atIdx = trimmed.IndexOf('@');
        if (atIdx > 0)
            trimmed = trimmed[..atIdx];

        return trimmed.Trim();
    }

    private static bool BareUsernamesEqual(string? u1, string? u2)
    {
        var b1 = ExtractBareUsername(u1);
        var b2 = ExtractBareUsername(u2);
        return b1.Length > 0 && b1.Equals(b2, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractHostWithoutPort(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return string.Empty;

        var s = endpoint.Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = s["https://".Length..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            s = s["http://".Length..];

        var slashIdx = s.IndexOf('/');
        if (slashIdx >= 0)
            s = s[..slashIdx];

        var colonIdx = s.IndexOf(':');
        if (colonIdx > 0)
            s = s[..colonIdx];

        return s.Trim();
    }

    private string? TryMatchOpenVpnProfileFile(string openVpnGuiExePath, ConnectionEntry entry)
    {
        var files = EnumerateOpenVpnProfileFiles(openVpnGuiExePath);
        if (files.Count == 0)
            return null;

        var rawVpnName = (entry.VpnName ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(rawVpnName))
        {
            var withoutExt = rawVpnName.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase)
                ? rawVpnName[..^5].Trim()
                : rawVpnName;

            var exact = files.FirstOrDefault(f =>
                Path.GetFileNameWithoutExtension(f).Equals(withoutExt, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(exact))
                return exact;

            var normTarget = CompactNormalize(withoutExt);
            if (!string.IsNullOrEmpty(normTarget))
            {
                var compactExact = files.FirstOrDefault(f =>
                    CompactNormalize(Path.GetFileNameWithoutExtension(f)).Equals(normTarget, StringComparison.Ordinal));
                if (!string.IsNullOrWhiteSpace(compactExact))
                    return compactExact;
            }

            var stemMatch = TryMatchUniqueByStem(files, rawVpnName);
            if (!string.IsNullOrWhiteSpace(stemMatch))
                return stemMatch;
        }

        foreach (var fallbackCandidate in new[] { entry.ClientName, entry.Name })
        {
            if (string.IsNullOrWhiteSpace(fallbackCandidate))
                continue;
            var match = TryMatchUniqueByStem(files, fallbackCandidate, exactStemOnly: true);
            if (!string.IsNullOrWhiteSpace(match))
                return match;
        }

        return null;
    }

    private static string? TryMatchUniqueByStem(IReadOnlyList<string> ovpnFiles, string candidateLabel, bool exactStemOnly = false)
    {
        var targetStem = ExtractProfileStem(candidateLabel);
        if (targetStem.Length < 3)
            return null;

        var exactStemMatches = ovpnFiles
            .Where(f => ExtractProfileStem(Path.GetFileNameWithoutExtension(f)).Equals(targetStem, StringComparison.Ordinal))
            .ToList();

        if (exactStemMatches.Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            return exactStemMatches[0];

        if (exactStemOnly || targetStem.Length < 4)
            return null;

        var partialMatches = ovpnFiles
            .Where(f =>
            {
                var fileStem = ExtractProfileStem(Path.GetFileNameWithoutExtension(f));
                return fileStem.Length >= 4 &&
                       (targetStem.Contains(fileStem, StringComparison.Ordinal) ||
                        fileStem.Contains(targetStem, StringComparison.Ordinal));
            })
            .ToList();

        if (partialMatches.Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            return partialMatches[0];

        return null;
    }

    private IReadOnlyList<string> EnumerateOpenVpnProfileFiles(string? openVpnExePath)
    {
        var files = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var configDir in GetOpenVpnConfigDirectories(openVpnExePath))
        {
            foreach (var ovpn in EnumerateFilesBounded(configDir, "*.ovpn", maxDepth: 2))
            {
                if (seenPaths.Add(ovpn))
                    files.Add(ovpn);
            }
        }

        return files;
    }

    private IReadOnlyList<string> GetOpenVpnConfigDirectories(string? openVpnExePath)
    {
        var dirs = new List<string>();
        void AddDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            foreach (var segment in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var expanded = Environment.ExpandEnvironmentVariables(segment.Trim().Trim('"'));
                if (Directory.Exists(expanded) && !dirs.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(expanded);
            }
        }

        if (_customOpenVpnConfigRoots is not null)
        {
            foreach (var root in _customOpenVpnConfigRoots)
                AddDir(root);
            return dirs;
        }

        if (!string.IsNullOrWhiteSpace(openVpnExePath))
        {
            try
            {
                var binDir = Path.GetDirectoryName(openVpnExePath);
                var openVpnRoot = !string.IsNullOrWhiteSpace(binDir) ? Directory.GetParent(binDir)?.FullName : null;
                if (!string.IsNullOrWhiteSpace(openVpnRoot))
                    AddDir(Path.Combine(openVpnRoot, "config"));
            }
            catch { }
        }

        foreach (var progRoot in GetProgramRoots())
            AddDir(Path.Combine(progRoot, "OpenVPN", "config"));

        if (_customProgramRoots is null)
        {
            try
            {
                using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\OpenVPN-GUI", writable: false);
                AddDir(hkcu?.GetValue("config_dir") as string);
            }
            catch { }

            try
            {
                using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OpenVPN", writable: false);
                AddDir(hklm?.GetValue("config_dir") as string);
            }
            catch { }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
                AddDir(Path.Combine(userProfile, "OpenVPN", "config"));

            AddDir(@"C:\Program Files\OpenVPN\config");
            AddDir(@"C:\Program Files (x86)\OpenVPN\config");
        }

        return dirs;
    }

    private bool RasPhonebookContainsEntry(string entryName)
    {
        var target = entryName.Trim();
        return ReadRasPhonebookEntries().Any(e => e.EntryName.Equals(target, StringComparison.OrdinalIgnoreCase));
    }

    private IReadOnlyList<(string EntryName, string? PhoneNumber)> ReadRasPhonebookEntries()
    {
        var results = new List<(string, string?)>();
        IEnumerable<string> pbkFiles;

        if (_customRasPhonebookFiles is not null)
        {
            pbkFiles = _customRasPhonebookFiles;
        }
        else if (_customProgramRoots is not null)
        {
            pbkFiles = Array.Empty<string>();
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            pbkFiles =
            [
                !string.IsNullOrWhiteSpace(appData) ? Path.Combine(appData, @"Microsoft\Network\Connections\Pbk\rasphone.pbk") : string.Empty,
                !string.IsNullOrWhiteSpace(commonAppData) ? Path.Combine(commonAppData, @"Microsoft\Network\Connections\Pbk\rasphone.pbk") : string.Empty
            ];
        }

        foreach (var pbk in pbkFiles)
        {
            if (string.IsNullOrWhiteSpace(pbk) || !File.Exists(pbk))
                continue;

            try
            {
                string? currentSection = null;
                string? currentServer = null;

                void FlushSection()
                {
                    if (!string.IsNullOrWhiteSpace(currentSection))
                        results.Add((currentSection, currentServer));
                    currentSection = null;
                    currentServer = null;
                }

                foreach (var raw in File.ReadLines(pbk))
                {
                    var line = raw.Trim();
                    if (line.Length > 2 && line.StartsWith('[') && line.EndsWith(']'))
                    {
                        FlushSection();
                        currentSection = line[1..^1].Trim();
                    }
                    else if (currentSection is not null &&
                             line.StartsWith("PhoneNumber=", StringComparison.OrdinalIgnoreCase) &&
                             string.IsNullOrWhiteSpace(currentServer))
                    {
                        var val = line["PhoneNumber=".Length..].Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                            currentServer = val;
                    }
                }
                FlushSection();
            }
            catch { }
        }

        return results;
    }

    private void DiscoverDrayTekProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        var candidateDirs = new List<string>();
        void AddDir(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && !candidateDirs.Contains(path, StringComparer.OrdinalIgnoreCase))
                candidateDirs.Add(path);
        }

        if (_customDrayTekConfigRoots is not null)
        {
            foreach (var root in _customDrayTekConfigRoots)
                AddDir(root);
        }
        else
        {
            AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"DrayTek\SmartVPN"));
            AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"DrayTek\SmartVPN"));
            AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DrayTek\SmartVPN"));

            var drayTekVendor = KnownVendors.FirstOrDefault(v => v.DisplayName == "DrayTek Smart VPN Client");
            var exe = drayTekVendor is not null ? TryLocateVendorExecutableOrShortcut(drayTekVendor) : null;
            if (!string.IsNullOrWhiteSpace(exe))
                AddDir(Path.GetDirectoryName(exe));
        }

        foreach (var dir in candidateDirs)
        {
            var profileFiles = EnumerateFilesBounded(dir, "*.cfg", maxDepth: 1)
                .Concat(EnumerateFilesBounded(dir, "*.ini", maxDepth: 1))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var file in profileFiles)
            {
                var fileName = Path.GetFileName(file);
                if (!fileName.Contains("profile", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Contains("smartvpn", StringComparison.OrdinalIgnoreCase) &&
                    !fileName.Equals("profiles.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ParseDrayTekProfileFile(file, addProfile);
            }
        }

        if (_customProgramRoots is null && _customDrayTekConfigRoots is null)
            DiscoverDrayTekRegistryProfiles(addProfile);
    }

    private static void ParseDrayTekProfileFile(string filePath, Action<DiscoveredVpnProfile> addProfile)
    {
        try
        {
            var content = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(content))
                return;

            var trimmed = content.TrimStart();
            if (trimmed.StartsWith('<'))
            {
                ParseDrayTekXmlProfiles(trimmed, filePath, addProfile);
                return;
            }

            string? currentSection = null;
            string? explicitName = null;
            string? server = null;
            string? port = null;
            string? username = null;

            void Flush()
            {
                var profileName = !string.IsNullOrWhiteSpace(explicitName) ? explicitName : currentSection;
                if (!string.IsNullOrWhiteSpace(profileName) &&
                    !profileName.Equals("General", StringComparison.OrdinalIgnoreCase) &&
                    !profileName.Equals("Settings", StringComparison.OrdinalIgnoreCase) &&
                    !profileName.Equals("Global", StringComparison.OrdinalIgnoreCase) &&
                    !profileName.Equals("Config", StringComparison.OrdinalIgnoreCase))
                {
                    var fullServer = !string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(port) && !server.Contains(':')
                        ? $"{server}:{port}"
                        : server;
                    addProfile(new DiscoveredVpnProfile(
                        profileName.Trim(),
                        "DrayTek Smart VPN Client",
                        fullServer,
                        filePath,
                        ConfiguredUsername: username));
                }

                currentSection = null;
                explicitName = null;
                server = null;
                port = null;
                username = null;
            }

            foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.Length > 2 && line.StartsWith('[') && line.EndsWith(']'))
                {
                    Flush();
                    currentSection = line[1..^1].Trim();
                    continue;
                }

                var eqIdx = line.IndexOf('=');
                if (eqIdx <= 0 || currentSection is null)
                    continue;

                var key = line[..eqIdx].Trim();
                var value = line[(eqIdx + 1)..].Trim();
                if (string.IsNullOrEmpty(value))
                    continue;

                // Nunca lê nem armazena campos de senha/segredo/chave
                if (IsSensitiveConfigKey(key))
                    continue;

                if (key.Equals("ProfileName", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Name", StringComparison.OrdinalIgnoreCase))
                {
                    explicitName = value;
                }
                else if (key.Equals("Server", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("ServerIP", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("IP", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("VpnServer", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("RemoteIP", StringComparison.OrdinalIgnoreCase))
                {
                    server = value;
                }
                else if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("SslPort", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) && parsedPort > 0)
                        port = parsedPort.ToString(CultureInfo.InvariantCulture);
                }
                else if (key.Equals("Username", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("UserName", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    username = SanitizeRegistryUsername(value);
                }
            }

            Flush();
        }
        catch { }
    }

    private static void ParseDrayTekXmlProfiles(string xmlContent, string filePath, Action<DiscoveredVpnProfile> addProfile)
    {
        try
        {
            var doc = XDocument.Parse(xmlContent);
            foreach (var elem in doc.Descendants().Where(e =>
                         e.Name.LocalName.Equals("Profile", StringComparison.OrdinalIgnoreCase) ||
                         e.Name.LocalName.Equals("Entry", StringComparison.OrdinalIgnoreCase)))
            {
                var name = elem.Attribute("Name")?.Value
                           ?? elem.Elements().FirstOrDefault(c => c.Name.LocalName.Equals("ProfileName", StringComparison.OrdinalIgnoreCase) || c.Name.LocalName.Equals("Name", StringComparison.OrdinalIgnoreCase))?.Value;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var server = elem.Elements().FirstOrDefault(c =>
                    c.Name.LocalName.Equals("Server", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.LocalName.Equals("ServerIP", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.LocalName.Equals("Host", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

                var port = elem.Elements().FirstOrDefault(c =>
                    c.Name.LocalName.Equals("Port", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.LocalName.Equals("SslPort", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

                var user = elem.Elements().FirstOrDefault(c =>
                    c.Name.LocalName.Equals("Username", StringComparison.OrdinalIgnoreCase) ||
                    c.Name.LocalName.Equals("User", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

                var fullServer = !string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(port) && !server.Contains(':')
                    ? $"{server}:{port}"
                    : server;

                addProfile(new DiscoveredVpnProfile(
                    name.Trim(),
                    "DrayTek Smart VPN Client",
                    fullServer,
                    filePath,
                    ConfiguredUsername: SanitizeRegistryUsername(user)));
            }
        }
        catch { }
    }

    private static bool IsSensitiveConfigKey(string key)
    {
        var norm = CompactNormalize(key);
        return norm.Contains("pass", StringComparison.Ordinal) ||
               norm.Contains("pwd", StringComparison.Ordinal) ||
               norm.Contains("psk", StringComparison.Ordinal) ||
               norm.Contains("secret", StringComparison.Ordinal) ||
               norm.Contains("preshared", StringComparison.Ordinal) ||
               norm.Contains("token", StringComparison.Ordinal) ||
               norm.Contains("key", StringComparison.Ordinal);
    }

    private static void DiscoverDrayTekRegistryProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        string[] subKeys =
        [
            @"Software\DrayTek\SmartVPNClient\Profiles",
            @"Software\DrayTek\SmartVPNClient\Profile",
            @"Software\DrayTek\SmartVPNClient"
        ];

        foreach (var sub in subKeys)
        {
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(sub, writable: false);
                if (root is null)
                    continue;

                foreach (var childName in root.GetSubKeyNames())
                {
                    if (childName.Equals("Profiles", StringComparison.OrdinalIgnoreCase) ||
                        childName.Equals("Profile", StringComparison.OrdinalIgnoreCase) ||
                        childName.Equals("Settings", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    using var profileKey = root.OpenSubKey(childName, writable: false);
                    var displayName = (profileKey?.GetValue("ProfileName") as string)?.Trim();
                    var server = (profileKey?.GetValue("Server") as string ?? profileKey?.GetValue("ServerIP") as string)?.Trim();
                    var user = SanitizeRegistryUsername(profileKey?.GetValue("Username") as string ?? profileKey?.GetValue("User") as string);
                    addProfile(new DiscoveredVpnProfile(
                        !string.IsNullOrWhiteSpace(displayName) ? displayName : childName,
                        "DrayTek Smart VPN Client",
                        server,
                        ConfiguredUsername: user));
                }
            }
            catch { }
        }
    }

    private static void DiscoverFortiClientRegistryProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        // Cobre tanto SSL-VPN quanto IPsec, em HKCU ("VPNs Pessoais" do FortiClient 7.x) e HKLM (túneis globais)
        var subKeys = new[]
        {
            @"Software\Fortinet\FortiClient\Sslvpn\Tunnels",
            @"Software\Fortinet\FortiClient\IPSec\Tunnels",
            @"SOFTWARE\WOW6432Node\Fortinet\FortiClient\Sslvpn\Tunnels",
            @"SOFTWARE\WOW6432Node\Fortinet\FortiClient\IPSec\Tunnels"
        };

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var sub in subKeys)
            {
                try
                {
                    using var tunnelsKey = hive.OpenSubKey(sub, writable: false);
                    if (tunnelsKey is null) continue;
                    foreach (var name in tunnelsKey.GetSubKeyNames())
                    {
                        using var tunnel = tunnelsKey.OpenSubKey(name, writable: false);
                        var server = (tunnel?.GetValue("Server") as string)?.Trim();
                        // Lê apenas o nome de usuário não secreto salvo no perfil (nunca lê DATA1/DATA2 criptografados)
                        var savedUser = SanitizeRegistryUsername(tunnel?.GetValue("DATA3") as string)
                                        ?? SanitizeRegistryUsername(tunnel?.GetValue("username") as string);
                        addProfile(new DiscoveredVpnProfile(name, "FortiClient", server, ConfiguredUsername: savedUser));
                    }
                }
                catch { }
            }
        }
    }

    private static void DiscoverOpenConnectRegistryProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        var subKeys = new[]
        {
            @"Software\OpenConnect-GUI Team\OpenConnect-GUI\vpn",
            @"Software\OpenConnect-GUI Team\OpenConnect-GUI\servers",
            @"Software\OpenConnect-GUI\vpn",
            @"Software\OpenConnect-GUI\servers"
        };

        foreach (var sub in subKeys)
        {
            try
            {
                using var vpnKey = Registry.CurrentUser.OpenSubKey(sub, writable: false);
                if (vpnKey is null) continue;
                foreach (var name in vpnKey.GetSubKeyNames())
                {
                    using var profileKey = vpnKey.OpenSubKey(name, writable: false);
                    var server = (profileKey?.GetValue("server") as string)?.Trim();
                    var savedUser = SanitizeRegistryUsername(profileKey?.GetValue("username") as string);
                    addProfile(new DiscoveredVpnProfile(Uri.UnescapeDataString(name), "OpenConnect GUI", server, ConfiguredUsername: savedUser));
                }
            }
            catch { }
        }
    }

    private static string? SanitizeRegistryUsername(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim('\0', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0 || trimmed.Length > 128)
            return null;

        if (trimmed.Any(char.IsControl))
            return null;

        return trimmed;
    }

    private static void DiscoverCiscoXmlProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(commonAppData))
            return;

        var dirs = new[]
        {
            Path.Combine(commonAppData, @"Cisco\Cisco Secure Client\VPN\Profile"),
            Path.Combine(commonAppData, @"Cisco\Cisco AnyConnect Secure Mobility Client\Profile")
        };

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var xmlFile in EnumerateFilesBounded(dir, "*.xml", maxDepth: 1))
            {
                try
                {
                    var doc = XDocument.Load(xmlFile);
                    foreach (var hostEntry in doc.Descendants().Where(e => e.Name.LocalName == "HostEntry"))
                    {
                        var hostName = hostEntry.Elements().FirstOrDefault(e => e.Name.LocalName == "HostName")?.Value?.Trim();
                        var hostAddr = hostEntry.Elements().FirstOrDefault(e => e.Name.LocalName == "HostAddress")?.Value?.Trim();
                        var profileName = !string.IsNullOrWhiteSpace(hostName) ? hostName : hostAddr;
                        if (!string.IsNullOrWhiteSpace(profileName))
                            addProfile(new DiscoveredVpnProfile(profileName, "Cisco Secure Client (AnyConnect)", hostAddr, xmlFile));
                    }
                }
                catch { }
            }
        }
    }

    private void DiscoverOpenVpnConnectProfiles(Action<DiscoveredVpnProfile> addProfile)
    {
        var connectProfiles = ReadOpenVpnConnectProfilesFromDisk();
        var seenIds = new HashSet<string>(connectProfiles.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

        if (_customProgramRoots is null && _customOpenVpnConnectDataRoots is null)
        {
            var vendor = KnownVendors.FirstOrDefault(v => v.DisplayName == "OpenVPN Connect");
            var exe = vendor is not null ? TryLocateVendorExecutableOrShortcut(vendor) : null;
            if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cliProfile in QueryOpenVpnConnectProfiles(exe))
                {
                    if (seenIds.Add(cliProfile.Id))
                        connectProfiles.Add(cliProfile);
                }
            }
        }

        foreach (var (id, name, host, username) in connectProfiles)
        {
            var label = !string.IsNullOrWhiteSpace(name) ? name : id;
            addProfile(new DiscoveredVpnProfile(label, "OpenVPN Connect", host, SourceDetail: id, ConfiguredUsername: username));
        }
    }

    private string? TryResolveOpenVpnConnectProfileId(
        string openVpnConnectExe,
        ConnectionEntry entry,
        string? resolvedProfileName,
        IReadOnlyList<DiscoveredVpnProfile> precomputedProfiles)
    {
        // Reaproveita perfis já descobertos em DiscoverInstalledVpnProfiles() quando SourceDetail contém o ID do OpenVPN Connect
        var profiles = precomputedProfiles
            .Where(p => p.SuggestedApp.Equals("OpenVPN Connect", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(p.SourceDetail))
            .Select(p => (Id: p.SourceDetail!, Name: p.ProfileName, Host: p.SuggestedServer, Username: p.ConfiguredUsername))
            .ToList();

        if (profiles.Count == 0 && _customProgramRoots is null && _customOpenVpnConnectDataRoots is null)
        {
            profiles.AddRange(ReadOpenVpnConnectProfilesFromDisk());
            if (profiles.Count == 0)
                profiles.AddRange(QueryOpenVpnConnectProfiles(openVpnConnectExe));
        }

        if (profiles.Count == 0)
            return null;

        var candidates = new List<string>();
        void AddCandidate(string? val)
        {
            if (!string.IsNullOrWhiteSpace(val) && !candidates.Contains(val.Trim(), StringComparer.OrdinalIgnoreCase))
                candidates.Add(val.Trim());
        }

        AddCandidate(resolvedProfileName);
        AddCandidate(entry.VpnName);
        AddCandidate(entry.ClientName);
        AddCandidate(entry.Name);

        foreach (var target in candidates)
        {
            var normTarget = CompactNormalize(target);
            var exactOrCompact = profiles.FirstOrDefault(p =>
                p.Id.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                (normTarget.Length > 0 && CompactNormalize(p.Name).Equals(normTarget, StringComparison.Ordinal)));

            if (!string.IsNullOrWhiteSpace(exactOrCompact.Id))
                return exactOrCompact.Id;

            var stemTarget = ExtractProfileStem(target);
            if (stemTarget.Length >= 3)
            {
                var stemMatches = profiles
                    .Where(p => ExtractProfileStem(p.Name).Equals(stemTarget, StringComparison.Ordinal))
                    .ToList();
                if (stemMatches.Count == 1)
                    return stemMatches[0].Id;
            }
        }

        var targetHost = ExtractHostWithoutPort(entry.VpnServer);
        if (!string.IsNullOrEmpty(targetHost))
        {
            var hostMatches = profiles
                .Where(p => string.Equals(ExtractHostWithoutPort(p.Host), targetHost, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hostMatches.Count == 1)
                return hostMatches[0].Id;

            var candidateUser = !string.IsNullOrWhiteSpace(entry.VpnUsername)
                ? ExtractBareUsername(entry.VpnUsername)
                : ExtractBareUsername(entry.Username);
            if (hostMatches.Count > 1 && !string.IsNullOrEmpty(candidateUser))
            {
                var byUser = hostMatches.Where(p => BareUsernamesEqual(p.Username, candidateUser)).ToList();
                if (byUser.Count == 1)
                    return byUser[0].Id;
            }
        }

        return null;
    }

    private List<(string Id, string Name, string? Host, string? Username)> ReadOpenVpnConnectProfilesFromDisk()
    {
        var results = new List<(string Id, string Name, string? Host, string? Username)>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddEntry(string? id, string? name, string? host, string? username)
        {
            if (string.IsNullOrWhiteSpace(id))
                return;
            var cleanId = id.Trim();
            if (!seenIds.Add(cleanId))
                return;

            var cleanName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : cleanId;
            results.Add((cleanId, cleanName, string.IsNullOrWhiteSpace(host) ? null : host.Trim(), SanitizeRegistryUsername(username)));
        }

        IEnumerable<string> dataRoots = _customOpenVpnConnectDataRoots is not null
            ? _customOpenVpnConnectDataRoots
            :
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenVPN Connect"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenVPN Connect")
            ];

        foreach (var root in dataRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            var configJsonPath = Path.Combine(root, "config.json");
            if (File.Exists(configJsonPath))
                ParseOpenVpnConnectConfigJson(configJsonPath, AddEntry);

            var profilesDir = Path.Combine(root, "profiles");
            if (Directory.Exists(profilesDir))
            {
                foreach (var ovpnFile in EnumerateFilesBounded(profilesDir, "*.ovpn", maxDepth: 1))
                {
                    var id = Path.GetFileNameWithoutExtension(ovpnFile);
                    var displayName = TryExtractOpenVpnConnectProfileCommentName(ovpnFile) ?? id;
                    var remote = TryExtractRemoteServerFromOvpnFile(ovpnFile);
                    AddEntry(id, displayName, remote, username: null);
                }
            }
        }

        return results;
    }

    private static void ParseOpenVpnConnectConfigJson(
        string configJsonPath,
        Action<string?, string?, string?, string?> addEntry)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configJsonPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (!root.TryGetProperty("profiles", out var profilesElem))
                return;

            if (profilesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in profilesElem.EnumerateArray())
                    ExtractOpenVpnConnectJsonItem(item, fallbackId: null, addEntry);
            }
            else if (profilesElem.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in profilesElem.EnumerateObject())
                    ExtractOpenVpnConnectJsonItem(prop.Value, fallbackId: prop.Name, addEntry);
            }
        }
        catch { }
    }

    private static void ExtractOpenVpnConnectJsonItem(
        JsonElement item,
        string? fallbackId,
        Action<string?, string?, string?, string?> addEntry)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return;

        static string? GetStr(JsonElement obj, params string[] names)
        {
            foreach (var name in names)
            {
                if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var val = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val.Trim();
                }
            }
            return null;
        }

        var id = GetStr(item, "id", "profileId", "profile_id") ?? fallbackId;
        var name = GetStr(item, "name", "displayName", "profileName", "title");
        var host = GetStr(item, "host", "serverHost", "remote", "server");
        var username = GetStr(item, "username", "user");
        addEntry(id, name, host, username);
    }

    private static string? TryExtractOpenVpnConnectProfileCommentName(string ovpnFilePath)
    {
        try
        {
            var lineCount = 0;
            foreach (var rawLine in File.ReadLines(ovpnFilePath))
            {
                if (++lineCount > 25)
                    break;

                var line = rawLine.Trim();
                if (line.StartsWith("# OVPN_ACCESS_SERVER_PROFILE=", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line["# OVPN_ACCESS_SERVER_PROFILE=".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val;
                }
            }
        }
        catch { }

        return null;
    }

    private static IReadOnlyList<(string Id, string Name, string? Host, string? Username)> QueryOpenVpnConnectProfiles(string openVpnConnectExe)
    {
        var list = new List<(string, string, string?, string?)>();
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = openVpnConnectExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--list-profiles");

            proc = Process.Start(psi);
            if (proc is null)
                return list;

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var exitTask = proc.WaitForExitAsync(timeoutCts.Token);
            Task.WhenAll(stdoutTask, exitTask).GetAwaiter().GetResult();

            var output = stdoutTask.Result;
            if (string.IsNullOrWhiteSpace(output))
                return list;

            var startIdx = output.IndexOf('[');
            var endIdx = output.LastIndexOf(']');
            if (startIdx < 0 || endIdx <= startIdx)
                return list;

            var jsonSlice = output[startIdx..(endIdx + 1)];
            using var doc = JsonDocument.Parse(jsonSlice);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    ExtractOpenVpnConnectJsonItem(item, fallbackId: null, (id, name, host, username) =>
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                            list.Add((id, name ?? id, host, username));
                    });
                }
            }
        }
        catch
        {
            try
            {
                if (proc is { HasExited: false })
                    proc.Kill(entireProcessTree: false);
            }
            catch { }
        }
        finally
        {
            proc?.Dispose();
        }

        return list;
    }
}
