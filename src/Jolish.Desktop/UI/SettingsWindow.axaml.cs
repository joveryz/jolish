using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Jolish.Core;
using Jolish.Api;

namespace Jolish.Desktop.UI;

public partial class SettingsWindow : Window
{
    private bool _saved;
    private bool _loaded;

    public SettingsWindow()
    {
        InitializeComponent();

        var settings = App.Current.Settings;
        FillModels(ModelBox, settings.Model);
        FillModels(ApiServerModelBox, settings.ApiServerModel);
        if (!App.Current.Copilot.IsConnected)
        {
            ModelHint.Text = "Not connected to Copilot yet, so available models can't be listed. Reopen Settings once connected.";
        }

        HotkeyBox.Text = settings.Hotkey;
        AskHotkeyBox.Text = settings.AskHotkey;
        HotkeyHint.Text = $"Opens the Ask window. Click a box and press the key combination (must include Ctrl, Alt or {(OperatingSystem.IsMacOS() ? "Cmd" : "Win")}).";
        foreach (var box in new[] { HotkeyBox, AskHotkeyBox })
        {
            box.AddHandler(KeyDownEvent, Hotkey_KeyDown, RoutingStrategies.Tunnel);
        }

        ThemeBox.ItemsSource = Enum.GetValues<AppTheme>();
        ThemeBox.SelectedItem = settings.Theme;
        ReviewDirBox.Text = settings.ReviewDirectory;
        StartupBox.Content = OperatingSystem.IsWindows() ? "Start with Windows" : "Start at login";
        StartupBox.IsChecked = settings.StartWithWindows;
        ApiServerBox.IsChecked = settings.ApiServerEnabled;
        ApiServerPortBox.Text = settings.ApiServerPort.ToString(CultureInfo.InvariantCulture);
        ApiServerConcurrencyBox.Text = settings.ApiServerConcurrency.ToString(CultureInfo.InvariantCulture);
        ApiServerConcurrencyHint.Text = $"requests handled at once ({ApiServerDefaults.MinConcurrency}–{ApiServerDefaults.MaxConcurrency}); more wait in line";
        ApiServerKeyBox.Text = string.IsNullOrEmpty(settings.ApiServerKey) ? ApiServerDefaults.NewKey() : settings.ApiServerKey;
        ApiServerPanel.IsEnabled = settings.ApiServerEnabled;
        PromptEnToZhBox.Text = settings.EffectiveEnToZh;
        PromptZhToEnBox.Text = settings.EffectiveZhToEn;
        PromptPolishBox.Text = settings.EffectivePolish;
        PromptAskBox.Text = settings.EffectiveAsk;

        // The theme previews live; put it back if the window closes without saving.
        Closed += (_, _) =>
        {
            if (!_saved)
            {
                App.ApplyTheme(App.Current.Settings.Theme);
            }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
        };
        _loaded = true;
    }

    /// <summary>"(Default)" plus the account's models; a saved model the account doesn't list stays selectable.</summary>
    private static void FillModels(ComboBox box, string? selected)
    {
        var models = App.Current.Copilot.Models;
        box.Items.Add(new ComboBoxItem { Content = "(Default — chosen by Copilot)", Tag = "" });
        foreach (var model in models)
        {
            box.Items.Add(new ComboBoxItem { Content = model.Display, Tag = model.Id });
        }

        if (!string.IsNullOrEmpty(selected) && models.All(m => m.Id != selected))
        {
            box.Items.Add(new ComboBoxItem { Content = selected, Tag = selected });
        }

        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == (selected ?? "")) ?? box.Items[0];
    }

    private static string? SelectedModel(ComboBox box) => box.SelectedItem is ComboBoxItem { Tag: string { Length: > 0 } id } ? id : null;

    private void ApiServerBox_Changed(object? sender, RoutedEventArgs e) => ApiServerPanel.IsEnabled = ApiServerBox.IsChecked == true;

    private void ApiServerPortBox_TextChanged(object? sender, TextChangedEventArgs e) =>
        ApiServerUrlBox.Text = TryParsePort(ApiServerPortBox.Text, out var port) ? ApiServerDefaults.EndpointUrl(port) : "";

    private static bool TryParsePort(string? text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1024 and <= 65535;

    private async void CopyApiServerUrl_Click(object? sender, RoutedEventArgs e) => await CopyAsync(ApiServerUrlBox.Text);

    private async void CopyApiServerKey_Click(object? sender, RoutedEventArgs e) => await CopyAsync(ApiServerKeyBox.Text);

    private void NewApiServerKey_Click(object? sender, RoutedEventArgs e) => ApiServerKeyBox.Text = ApiServerDefaults.NewKey();

    private async Task CopyAsync(string? text)
    {
        if (!string.IsNullOrEmpty(text) && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void ThemeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loaded && ThemeBox.SelectedItem is AppTheme theme)
        {
            App.ApplyTheme(theme);
        }
    }

    private void Hotkey_KeyDown(object? sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key is Key.Tab or Key.Escape or Key.Enter)
        {
            return;
        }

        if (Hotkey.FromKeyPress(e.Key, e.KeyModifiers) is not { } hotkey)
        {
            return; // a bare modifier or an unsupported key
        }

        if (hotkey.IsValid)
        {
            ((TextBox)sender!).Text = hotkey.ToString();
            ErrorText.Text = "";
        }
        else
        {
            ErrorText.Text = $"The hotkey must include Ctrl, Alt or {(OperatingSystem.IsMacOS() ? "Cmd" : "Win")}.";
        }
    }

    private async void Browse_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { AllowMultiple = false, Title = "Review book folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            ReviewDirBox.Text = path;
        }
    }

    private void ResetPrompts_Click(object? sender, RoutedEventArgs e)
    {
        PromptEnToZhBox.Text = Prompts.EnToZh;
        PromptZhToEnBox.Text = Prompts.ZhToEn;
        PromptPolishBox.Text = Prompts.Polish;
        PromptAskBox.Text = Prompts.Ask;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var app = App.Current;
        var reviewDir = ReviewDirBox.Text?.Trim() ?? "";
        if (reviewDir.Length == 0 || !Path.IsPathFullyQualified(reviewDir))
        {
            ErrorText.Text = "The review book folder must be a full path.";
            return;
        }

        if (!Hotkey.TryParse(HotkeyBox.Text, out var translate) || !Hotkey.TryParse(AskHotkeyBox.Text, out var ask))
        {
            ErrorText.Text = "Invalid hotkey.";
            return;
        }

        if (translate == ask)
        {
            ErrorText.Text = "The translate and ask hotkeys must be different.";
            return;
        }

        if (!TryParsePort(ApiServerPortBox.Text, out var apiServerPort))
        {
            ErrorText.Text = "The API server port must be a number from 1024 to 65535.";
            return;
        }

        if (!int.TryParse(ApiServerConcurrencyBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var apiServerConcurrency)
            || apiServerConcurrency is < ApiServerDefaults.MinConcurrency or > ApiServerDefaults.MaxConcurrency)
        {
            ErrorText.Text = $"The API server concurrency must be a number from {ApiServerDefaults.MinConcurrency} to {ApiServerDefaults.MaxConcurrency}.";
            return;
        }

        var updated = app.Settings.Clone();
        updated.Model = SelectedModel(ModelBox);
        updated.Hotkey = translate.ToString();
        updated.AskHotkey = ask.ToString();
        updated.Theme = ThemeBox.SelectedItem is AppTheme theme ? theme : AppTheme.System;
        updated.ReviewDirectory = reviewDir;
        updated.StartWithWindows = StartupBox.IsChecked == true;
        updated.ApiServerEnabled = ApiServerBox.IsChecked == true;
        updated.ApiServerPort = apiServerPort;
        updated.ApiServerConcurrency = apiServerConcurrency;
        updated.ApiServerModel = SelectedModel(ApiServerModelBox);
        updated.ApiServerKey = ApiServerKeyBox.Text;
        // Store null when unchanged so future default-prompt improvements still apply.
        updated.PromptEnToZh = NullIfDefault(PromptEnToZhBox.Text, Prompts.EnToZh);
        updated.PromptZhToEn = NullIfDefault(PromptZhToEnBox.Text, Prompts.ZhToEn);
        updated.PromptPolish = NullIfDefault(PromptPolishBox.Text, Prompts.Polish);
        updated.PromptAsk = NullIfDefault(PromptAskBox.Text, Prompts.Ask);

        try
        {
            app.ApplySettings(updated);
            _saved = true;
            Close();
        }
        catch (Exception ex)
        {
            Log.Error("Save settings failed", ex);
            ErrorText.Text = $"Could not save: {ex.Message}";
        }
    }

    private static string? NullIfDefault(string? value, string defaultValue) =>
        string.IsNullOrWhiteSpace(value) || value.ReplaceLineEndings() == defaultValue.ReplaceLineEndings() ? null : value;
}
