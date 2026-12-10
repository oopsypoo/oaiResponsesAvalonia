using System;
using Avalonia.Controls;
using Avalonia.LogicalTree;

namespace oaiResponsesAvalonia.Views;

internal static class NativeWebViewShutdown
{
    // Detaches the native browser while its window is still alive so the WPE/WebKit
    // surface is torn down before the toplevel is destroyed, not during window teardown.
    public static void Detach(NativeWebView webView)
    {
        try
        {
            webView.IsVisible = false;
            switch (webView.GetLogicalParent())
            {
                case Panel panel: panel.Children.Remove(webView); break;
                case Decorator decorator: decorator.Child = null; break;
                case ContentControl content: content.Content = null; break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"WebView detach failed: {ex}");
        }
    }
}
