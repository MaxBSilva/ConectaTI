using System.Windows;
using System.Windows.Controls;
using ConectaTI.App.Services;
using ConectaTI.App.Services.Updates;

namespace ConectaTI.App.Views;

/// <summary>
/// Popup discreto e temático exibido quando uma nova versão oficial do ConectaTI
/// é detectada em MaxBSilva/ConectaTI.
/// </summary>
public sealed class UpdateAvailableDialog : Window
{
    public UpdatePromptDecision Decision { get; private set; } = UpdatePromptDecision.RemindLater;

    public UpdateAvailableDialog(UpdateCheckResult updateInfo)
    {
        Title = L.Text("ConectaTI — Nova versão disponível");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        MinWidth = 420;
        MaxHeight = 560;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        SetResourceReference(BackgroundProperty, "AppBackgroundBrush");
        SetResourceReference(ForegroundProperty, "PrimaryTextBrush");
        SetResourceReference(FontSizeProperty, "AppFontSize");
        LocalizedWindow.Attach(this);

        var root = new StackPanel { Margin = new Thickness(18) };

        root.Children.Add(new TextBlock
        {
            Text = L.Text("Nova versão disponível!"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var subtitle = new TextBlock
        {
            Text = L.Text("Há uma atualização oficial disponível para o ConectaTI em MaxBSilva/ConectaTI."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        root.Children.Add(subtitle);

        // Cartão com versão instalada -> nova versão
        var versionsCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };
        versionsCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        versionsCard.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");

        var versionStack = new StackPanel();
        var installedLine = new TextBlock
        {
            Text = L.Format("Versão instalada: v{0}", updateInfo.InstalledVersion),
            Margin = new Thickness(0, 0, 0, 4)
        };
        installedLine.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        versionStack.Children.Add(installedLine);

        var availableLine = new TextBlock
        {
            Text = L.Format("Nova versão: v{0}", updateInfo.AvailableVersion),
            FontWeight = FontWeights.SemiBold
        };
        availableLine.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        versionStack.Children.Add(availableLine);

        versionsCard.Child = versionStack;
        root.Children.Add(versionsCard);

        if (!string.IsNullOrWhiteSpace(updateInfo.ReleaseNotes))
        {
            var notesLabel = new TextBlock
            {
                Text = L.Text("Novidades desta versão:"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            root.Children.Add(notesLabel);

            var notesBox = new TextBox
            {
                Text = updateInfo.ReleaseNotes.Trim(),
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 140,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 12)
            };
            root.Children.Add(notesBox);
        }

        var preserveNotice = new TextBlock
        {
            Text = L.Text("Seus acessos, credenciais, configurações, backups e textos rápidos serão preservados automaticamente."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 14)
        };
        preserveNotice.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        root.Children.Add(preserveNotice);

        var buttonsPanel = new DockPanel { LastChildFill = false };

        var skipButton = new Button
        {
            Content = L.Text("Ignorar esta versão"),
            Padding = new Thickness(10, 6, 10, 6)
        };
        skipButton.Click += (_, _) =>
        {
            Decision = UpdatePromptDecision.SkipThisVersion;
            DialogResult = true;
            Close();
        };
        DockPanel.SetDock(skipButton, Dock.Left);
        buttonsPanel.Children.Add(skipButton);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(rightButtons, Dock.Right);

        var laterButton = new Button
        {
            Content = L.Text("Lembrar depois"),
            IsCancel = true,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        laterButton.Click += (_, _) =>
        {
            Decision = UpdatePromptDecision.RemindLater;
            DialogResult = false;
            Close();
        };
        rightButtons.Children.Add(laterButton);

        var updateButton = new Button
        {
            Content = L.Text("Atualizar agora"),
            IsDefault = true,
            Padding = new Thickness(14, 6, 14, 6)
        };
        updateButton.SetResourceReference(StyleProperty, "PrimaryButtonStyle");
        updateButton.Click += (_, _) =>
        {
            Decision = UpdatePromptDecision.UpdateNow;
            DialogResult = true;
            Close();
        };
        rightButtons.Children.Add(updateButton);

        buttonsPanel.Children.Add(rightButtons);
        root.Children.Add(buttonsPanel);

        Content = root;
    }
}
