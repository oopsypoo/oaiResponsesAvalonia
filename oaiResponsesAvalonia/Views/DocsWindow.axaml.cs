using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Markdig;
using oaiResponsesAvalonia.Services;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views;

public sealed partial class DocsWindow : Window
{
    private sealed record DocumentationEntry(string Title, string FilePath)
    {
        public override string ToString() => Title;
    }

    private readonly MarkdownViewerAssetServer _assetServer;
    private readonly MarkdownPipeline _markdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();
    private bool _viewerPageLoaded;
    private int _searchRequestVersion;

    public DocsWindow()
    {
        InitializeComponent();
        AddHandler(InputElement.KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);

        string assetsDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "MarkdownViewer");
        string templatePath = Path.Combine(assetsDirectory, "template.html");
        if (!File.Exists(templatePath))
            throw new FileNotFoundException("Markdown viewer template was not found.", templatePath);

        _assetServer = MarkdownViewerAssetServer.Start(assetsDirectory);
        DocsWebView.NavigationCompleted += DocsWebView_NavigationCompleted;
        Opened += (_, _) => DocsWebView.Navigate(_assetServer.TemplateUri);
        Closing += (_, _) => NativeWebViewShutdown.Detach(DocsWebView);
        Closed += DocsWindow_Closed;

        string docsDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "docs");
        if (Directory.Exists(docsDirectory))
        {
            foreach (string filePath in Directory.GetFiles(docsDirectory, "*.md", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileNameWithoutExtension(filePath);
                string title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
                    fileName.Replace('-', ' ').Replace('_', ' ').ToLowerInvariant());
                DocsList.Items.Add(new DocumentationEntry(title, filePath));
            }
        }

        if (DocsList.Items.Count > 0)
            DocsList.SelectedIndex = 0;
        else
            ViewerStatus.Text = $"No documentation files found in {docsDirectory}.";
    }

    private async void DocsWebView_NavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            ViewerStatus.Text = "Unable to load the documentation viewer.";
            return;
        }

        try
        {
            await WaitForViewerScriptAsync();
            _viewerPageLoaded = true;
            await RenderSelectedDocumentAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to initialize documentation viewer: {ex}");
            ViewerStatus.Text = "Unable to initialize the documentation viewer.";
        }
    }

    private async Task WaitForViewerScriptAsync()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (await IsViewerScriptReadyAsync())
                return;

            await Task.Delay(100);
        }

        throw new InvalidOperationException("The Markdown viewer script did not initialize after navigation completed.");
    }

    private async Task<bool> IsViewerScriptReadyAsync()
    {
        try
        {
            string? result = await DocsWebView.InvokeScript(
                "Boolean(window.markdownViewer && typeof window.markdownViewer.setContent === 'function') ? 1 : 0;");
            return string.Equals(result?.Trim().Trim('\"'), "1", StringComparison.Ordinal);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Unable to invoke script before any page was loaded", StringComparison.Ordinal))
        {
            return false;
        }
    }

    private async void DocsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        await RenderSelectedDocumentAsync();
    }

    private async Task RenderSelectedDocumentAsync()
    {
        if (!_viewerPageLoaded || DocsList.SelectedItem is not DocumentationEntry entry)
            return;

        try
        {
            string markdown = await File.ReadAllTextAsync(entry.FilePath);
            string htmlBody = Markdown.ToHtml(markdown, _markdownPipeline);
            string jsArgument = JsonSerializer.Serialize(htmlBody);
            await DocsWebView.InvokeScript($"window.markdownViewer.setContent({jsArgument}); 'ok';");
            await DocsWebView.InvokeScript("window.scrollTo(0, 0); 'ok';");
            ViewerStatus.Text = string.Empty;
            if (SearchBar.IsVisible && !string.IsNullOrWhiteSpace(SearchBox.Text))
                await UpdateSearchAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to render documentation '{entry.FilePath}': {ex}");
            ViewerStatus.Text = $"Unable to display documentation: {entry.Title}.";
        }
    }

    private async void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 && e.Key == Key.F)
        {
            OpenSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && SearchBar.IsVisible)
        {
            await CloseSearchAsync();
            e.Handled = true;
        }
    }

    private void OpenSearch()
    {
        SearchBar.IsVisible = true;
        FindButton.IsVisible = false;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OpenSearch_Click(object? sender, RoutedEventArgs e) => OpenSearch();

    private async void CloseSearch_Click(object? sender, RoutedEventArgs e) => await CloseSearchAsync();

    private async void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        await UpdateSearchAsync();
    }

    private async void PreviousMatch_Click(object? sender, RoutedEventArgs e)
    {
        await MoveSearchAsync(-1);
    }

    private async void NextMatch_Click(object? sender, RoutedEventArgs e)
    {
        await MoveSearchAsync(1);
    }

    private async void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await MoveSearchAsync(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            await CloseSearchAsync();
            e.Handled = true;
        }
    }

    private async Task UpdateSearchAsync()
    {
        if (!_viewerPageLoaded || !SearchBar.IsVisible)
        {
            SearchStatus.Text = string.Empty;
            return;
        }

        if (string.IsNullOrWhiteSpace(SearchBox.Text))
            SearchStatus.Text = string.Empty;

        int requestVersion = ++_searchRequestVersion;
        try
        {
            string query = JsonSerializer.Serialize(SearchBox.Text ?? string.Empty);
            string? result = await DocsWebView.InvokeScript($"window.markdownViewer.findMatches({query});");
            if (requestVersion == _searchRequestVersion)
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    SearchStatus.Text = string.Empty;
                else
                    UpdateSearchStatus(result);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to search documentation: {ex}");
            if (requestVersion == _searchRequestVersion)
                SearchStatus.Text = "Search unavailable";
        }
    }

    private async Task MoveSearchAsync(int direction)
    {
        if (!_viewerPageLoaded)
            return;

        try
        {
            string? result = await DocsWebView.InvokeScript(
                $"window.markdownViewer.moveToNextMatch({direction.ToString(CultureInfo.InvariantCulture)});");
            UpdateSearchStatus(result);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to move through documentation search results: {ex}");
            SearchStatus.Text = "Search unavailable";
        }
    }

    private void UpdateSearchStatus(string? result)
    {
        string normalized = result?.Trim().Trim('\"') ?? string.Empty;
        string[] values = normalized.Split(':');
        if (values.Length == 2 &&
            int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int total) &&
            int.TryParse(values[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int current))
        {
            SearchStatus.Text = total == 0 ? "No matches" : $"{current} of {total}";
        }
    }

    private async Task CloseSearchAsync()
    {
        SearchBar.IsVisible = false;
        FindButton.IsVisible = true;
        SearchBox.Text = string.Empty;
        SearchStatus.Text = string.Empty;
        _searchRequestVersion++;

        if (_viewerPageLoaded)
        {
            try
            {
                await DocsWebView.InvokeScript("window.markdownViewer.findMatches('');");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to clear documentation search: {ex}");
                ViewerStatus.Text = "Unable to clear documentation search highlights.";
            }
        }

        DocsList.Focus();
    }

    private async void DocsWindow_Closed(object? sender, EventArgs e)
    {
        await _assetServer.DisposeAsync();
    }
}
