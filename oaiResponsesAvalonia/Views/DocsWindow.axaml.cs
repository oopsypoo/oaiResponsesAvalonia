using Avalonia.Controls;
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

    public DocsWindow()
    {
        InitializeComponent();

        string assetsDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "MarkdownViewer");
        string templatePath = Path.Combine(assetsDirectory, "template.html");
        if (!File.Exists(templatePath))
            throw new FileNotFoundException("Markdown viewer template was not found.", templatePath);

        _assetServer = MarkdownViewerAssetServer.Start(assetsDirectory);
        DocsWebView.NavigationCompleted += DocsWebView_NavigationCompleted;
        Opened += (_, _) => DocsWebView.Navigate(_assetServer.TemplateUri);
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
    }

    private async void DocsWebView_NavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
            return;

        try
        {
            await WaitForViewerScriptAsync();
            _viewerPageLoaded = true;
            await RenderSelectedDocumentAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to initialize documentation viewer: {ex}");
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
            await DocsWebView.InvokeScript($"window.markdownViewer.setContent({jsArgument});");
            await DocsWebView.InvokeScript("window.scrollTo(0, 0);");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to render documentation '{entry.FilePath}': {ex}");
        }
    }

    private async void DocsWindow_Closed(object? sender, EventArgs e)
    {
        await _assetServer.DisposeAsync();
    }
}
