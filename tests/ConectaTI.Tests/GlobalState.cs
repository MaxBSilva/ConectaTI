using System.Runtime.CompilerServices;
using ConectaTI.App.Localization;
using ConectaTI.App.Models;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace ConectaTI.Tests;

internal static class TestSuiteBootstrap
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Garante idioma determinístico (pt-BR) em runners Windows com cultura en-US (GitHub Actions),
        // independentemente da ordem de execução das classes xUnit.
        LocalizationService.Current.SetLanguage(AppLanguage.Portuguese);
    }
}
