using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace ConectaTI.App.Services;

public enum WindowsStartupMode
{
    Disabled = 0,
    RegistryRun = 1,
    ScheduledTask = 2
}

public sealed record WindowsStartupRegistrationResult(
    bool Success,
    WindowsStartupMode ActiveMode,
    string StatusMessage);

/// <summary>
/// Gerencia a inicialização automática do ConectaTI com o Windows em dois modos:
/// - Prioritário (Agendador de Tarefas / ONLOGON com atraso zero e prioridade normal, evitando a fila atrasada de HKCU\...\Run);
/// - Padrão (Registro HKCU\Software\Microsoft\Windows\CurrentVersion\Run, sem elevação).
/// Garante ausência de duplicidade entre os dois mecanismos e fallback seguro caso UAC seja cancelado.
/// </summary>
public static class WindowsStartupPriorityService
{
    public const string DefaultTaskName = "ConectaTI_Startup";
    public const string RegisterTaskArg = "--register-startup-task";
    public const string UnregisterTaskArg = "--unregister-startup-task";
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string DefaultRunValueName = "ConectaTI_QuickTexts";

    public static string BuildScheduledTaskXml(
        string executablePath,
        string arguments,
        string userId,
        string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("Caminho do executável inválido.", nameof(executablePath));

        var safeUser = SecurityElement.Escape(string.IsNullOrWhiteSpace(userId) ? GetCurrentUserId() : userId.Trim()) ?? string.Empty;
        var safeExe = SecurityElement.Escape(executablePath.Trim()) ?? string.Empty;
        var safeArgs = SecurityElement.Escape((arguments ?? string.Empty).Trim()) ?? string.Empty;
        var resolvedWorkDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? (Path.GetDirectoryName(executablePath.Trim()) ?? string.Empty)
            : workingDirectory.Trim();
        var safeWorkDir = SecurityElement.Escape(resolvedWorkDir) ?? string.Empty;

        var argsElement = string.IsNullOrEmpty(safeArgs)
            ? string.Empty
            : $"\r\n      <Arguments>{safeArgs}</Arguments>";
        var workDirElement = string.IsNullOrEmpty(safeWorkDir)
            ? string.Empty
            : $"\r\n      <WorkingDirectory>{safeWorkDir}</WorkingDirectory>";

        return
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo>\r\n" +
            "    <Author>ConectaTI</Author>\r\n" +
            "    <Description>Inicia o ConectaTI imediatamente no logon do usuário atual sem o atraso da fila de inicialização do Windows Explorer.</Description>\r\n" +
            "  </RegistrationInfo>\r\n" +
            "  <Triggers>\r\n" +
            "    <LogonTrigger>\r\n" +
            "      <Enabled>true</Enabled>\r\n" +
            $"      <UserId>{safeUser}</UserId>\r\n" +
            "    </LogonTrigger>\r\n" +
            "  </Triggers>\r\n" +
            "  <Principals>\r\n" +
            "    <Principal id=\"Author\">\r\n" +
            $"      <UserId>{safeUser}</UserId>\r\n" +
            "      <LogonType>InteractiveToken</LogonType>\r\n" +
            "      <RunLevel>LeastPrivilege</RunLevel>\r\n" +
            "    </Principal>\r\n" +
            "  </Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
            "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
            "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
            "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
            "    <Enabled>true</Enabled>\r\n" +
            "    <Hidden>false</Hidden>\r\n" +
            "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
            "    <WakeToRun>false</WakeToRun>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <Priority>5</Priority>\r\n" +
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\">\r\n" +
            "    <Exec>\r\n" +
            $"      <Command>{safeExe}</Command>{argsElement}{workDirElement}\r\n" +
            "    </Exec>\r\n" +
            "  </Actions>\r\n" +
            "</Task>\r\n";
    }

    public static string GetCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!string.IsNullOrWhiteSpace(identity.Name))
                return identity.Name;
        }
        catch { }

        var domain = Environment.UserDomainName;
        var user = Environment.UserName;
        return string.IsNullOrWhiteSpace(domain) ? user : $"{domain}\\{user}";
    }

    public static bool TryHandleHelperCommand(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args == null || args.Length == 0)
            return false;

        var registerIdx = Array.IndexOf(args, RegisterTaskArg);
        if (registerIdx >= 0)
        {
            var exePath = registerIdx + 1 < args.Length && !string.IsNullOrWhiteSpace(args[registerIdx + 1])
                ? args[registerIdx + 1]
                : (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ConectaTI.exe"));
            var userId = registerIdx + 2 < args.Length && !string.IsNullOrWhiteSpace(args[registerIdx + 2])
                ? args[registerIdx + 2]
                : GetCurrentUserId();

            var ok = TryCreateScheduledTaskDirect(DefaultTaskName, exePath, StartupWebsitesService.WindowsStartupArg, userId);
            exitCode = ok ? 0 : 1;
            return true;
        }

        if (Array.IndexOf(args, UnregisterTaskArg) >= 0)
        {
            var ok = TryDeleteScheduledTaskDirect(DefaultTaskName);
            exitCode = ok ? 0 : 1;
            return true;
        }

        return false;
    }

    public static bool IsScheduledTaskRegistered(string taskName = DefaultTaskName)
    {
        var exitCode = RunSchtasks("/Query", "/TN", taskName);
        return exitCode == 0;
    }

    public static WindowsStartupMode GetEffectiveStartupMode(
        string? customRunValueName = null,
        Func<bool>? scheduledTaskExistsOverride = null)
    {
        var checkTask = scheduledTaskExistsOverride ?? (() => IsScheduledTaskRegistered(DefaultTaskName));
        try
        {
            if (checkTask())
                return WindowsStartupMode.ScheduledTask;
        }
        catch { }

        return IsRegistryRunEnabled(customRunValueName)
            ? WindowsStartupMode.RegistryRun
            : WindowsStartupMode.Disabled;
    }

    public static string GetModeDisplayText(WindowsStartupMode mode) => mode switch
    {
        WindowsStartupMode.ScheduledTask => L.Text("Ativo — Prioritário (Agendador de Tarefas, sem atraso do Explorer)"),
        WindowsStartupMode.RegistryRun => L.Text("Ativo — Padrão (Registro do Windows)"),
        _ => L.Text("Desativado")
    };

    public static WindowsStartupRegistrationResult ApplyStartupRegistration(
        bool enabled,
        bool prioritize,
        string? customRunValueName = null,
        string? exePathOverride = null,
        Func<string, string, string, bool>? createTaskOverride = null,
        Func<bool>? deleteTaskOverride = null)
    {
        var runName = string.IsNullOrWhiteSpace(customRunValueName) ? DefaultRunValueName : customRunValueName!;
        var exePath = string.IsNullOrWhiteSpace(exePathOverride)
            ? (Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ConectaTI.exe"))
            : exePathOverride!;

        if (!enabled)
        {
            SetRegistryRun(runName, enabled: false, exePath);
            if (deleteTaskOverride != null)
            {
                deleteTaskOverride();
            }
            else if (IsScheduledTaskRegistered(DefaultTaskName))
            {
                if (!TryDeleteScheduledTaskDirect(DefaultTaskName))
                    TryRunElevatedStartupHelper(UnregisterTaskArg);
            }

            return new WindowsStartupRegistrationResult(
                true,
                WindowsStartupMode.Disabled,
                L.Text("Inicialização automática com o Windows desativada."));
        }

        if (!prioritize)
        {
            SetRegistryRun(runName, enabled: true, exePath);
            if (deleteTaskOverride != null)
            {
                deleteTaskOverride();
            }
            else if (IsScheduledTaskRegistered(DefaultTaskName))
            {
                if (!TryDeleteScheduledTaskDirect(DefaultTaskName))
                    TryRunElevatedStartupHelper(UnregisterTaskArg);
            }

            return new WindowsStartupRegistrationResult(
                true,
                WindowsStartupMode.RegistryRun,
                L.Text("Inicialização automática configurada no modo padrão (Registro do Windows)."));
        }

        // Modo prioritário: cria tarefa ONLOGON no Agendador de Tarefas e remove duplicata de HKCU\...\Run
        var userId = GetCurrentUserId();
        bool taskCreated;
        if (createTaskOverride != null)
        {
            taskCreated = createTaskOverride(exePath, StartupWebsitesService.WindowsStartupArg, userId);
        }
        else
        {
            taskCreated = TryCreateScheduledTaskDirect(DefaultTaskName, exePath, StartupWebsitesService.WindowsStartupArg, userId);
            if (!taskCreated)
            {
                taskCreated = TryRunElevatedStartupHelper(RegisterTaskArg, exePath, userId)
                              && IsScheduledTaskRegistered(DefaultTaskName);
            }
        }

        if (taskCreated)
        {
            // Remove HKCU\...\Run para não abrir duas instâncias no logon
            SetRegistryRun(runName, enabled: false, exePath);
            return new WindowsStartupRegistrationResult(
                true,
                WindowsStartupMode.ScheduledTask,
                L.Text("Inicialização prioritária ativada no Agendador de Tarefas (sem atraso do Windows Explorer)."));
        }

        // Fallback transparente para o modo padrão caso UAC seja cancelado ou restrito por política
        SetRegistryRun(runName, enabled: true, exePath);
        return new WindowsStartupRegistrationResult(
            false,
            WindowsStartupMode.RegistryRun,
            L.Text("Não foi possível registrar a tarefa prioritária (permissão cancelada ou restrita). Mantida a inicialização padrão pelo Registro do Windows."));
    }

    public static bool IsRegistryRunEnabled(string? customRunValueName = null)
    {
        var targetName = string.IsNullOrWhiteSpace(customRunValueName) ? DefaultRunValueName : customRunValueName!;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            return key?.GetValue(targetName) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void SetRegistryRun(string runName, bool enabled, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistrySubKey);
            if (key is null) return;
            if (enabled)
                key.SetValue(runName, HotKeyTextService.BuildStartupRegistryValue(exePath));
            else
                key.DeleteValue(runName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static bool TryCreateScheduledTaskDirect(string taskName, string exePath, string arguments, string userId)
    {
        var tempXmlPath = Path.Combine(Path.GetTempPath(), $"conectati-task-{Guid.NewGuid():N}.xml");
        try
        {
            var xml = BuildScheduledTaskXml(exePath, arguments, userId);
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
            return RunSchtasks("/Create", "/TN", taskName, "/XML", tempXmlPath, "/F") == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                    File.Delete(tempXmlPath);
            }
            catch { }
        }
    }

    private static bool TryDeleteScheduledTaskDirect(string taskName)
    {
        var code = RunSchtasks("/Delete", "/TN", taskName, "/F");
        return code == 0 || !IsScheduledTaskRegistered(taskName);
    }

    private static int RunSchtasks(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null) return -1;
            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(); } catch { }
                return -1;
            }
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static bool TryRunElevatedStartupHelper(params string[] helperArgs)
    {
        try
        {
            var selfPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
                return false;

            var quotedArgs = string.Join(" ", helperArgs.Select(a => $"\"{a.Replace("\"", "\\\"")}\""));
            var psi = new ProcessStartInfo
            {
                FileName = selfPath,
                Arguments = quotedArgs,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            if (!proc.WaitForExit(15000))
                return false;
            return proc.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Usuário cancelou o UAC
            return false;
        }
        catch
        {
            return false;
        }
    }
}
