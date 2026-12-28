using Avalonia.Controls;
using oaiResponsesAvalonia.Services;
using System;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views;

internal sealed class WebPreviewWindow : Window
{
    private readonly NativeWebView _webView;
    private readonly WebPreviewAssetServer? _server;
    private readonly Uri _entryUri;

    public WebPreviewWindow(string title, WebPreviewAssetServer server, Uri entryUri)
        : this(title, entryUri)
    {
        _server = server;
    }

    public WebPreviewWindow(string title, Uri entryUri)
    {
        _entryUri = entryUri;
        _webView = new NativeWebView();
        var host = new Grid();
        host.Children.Add(_webView);
        Title = $"Web Preview — {title}";
        Width = 1100;
        Height = 800;
        MinWidth = 600;
        MinHeight = 400;
        Content = host;

        Opened += (_, _) => _webView.Navigate(_entryUri);
        Closing += (_, _) => NativeWebViewShutdown.Detach(_webView);
        Closed += Window_Closed;
    }

    private async void Window_Closed(object? sender, EventArgs e)
    {
        if (_server is not null)
            await _server.DisposeAsync();
    }
}
