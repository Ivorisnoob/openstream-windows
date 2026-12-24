using System;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenStream.Core.Services;

namespace OpenStream.Controls;

/// <summary>An error or empty state in place of a page's content, with one action.</summary>
public sealed partial class ErrorState : UserControl
{
    private Action? _action;

    public ErrorState()
    {
        InitializeComponent();
    }

    public void ShowError(Exception error, Action retry)
    {
        if (error is TmdbException { Status: System.Net.HttpStatusCode.Unauthorized })
        {
            Show(
                "TMDB needs a key",
                "OpenStream reads its catalog from TMDB. Add a free API key in Settings to load Home, Search and title pages.",
                "\uE8D7",
                "Add API key",
                () => OpenStream.Helpers.Navigator.Go(typeof(OpenStream.Pages.SettingsPage)));
            return;
        }

        Show(
            ErrorText.Title(error),
            ErrorText.Describe(error),
            "\uE871",
            "Try again",
            retry);
    }

    public void ShowEmpty(string title, string message, string glyph, string? action = null, Action? onAction = null) =>
        Show(title, message, glyph, action, onAction);

    public void Show(
        string title,
        string message,
        string glyph,
        string? action = null,
        Action? onAction = null,
        string? details = null)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        GlyphIcon.Glyph = glyph;
        _action = onAction;
        ActionButton.Content = action;
        ActionButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        DetailsText.Text = details ?? "";
        DetailsExpander.Visibility = string.IsNullOrWhiteSpace(details) ? Visibility.Collapsed : Visibility.Visible;
        Visibility = Visibility.Visible;
    }

    private void OnActionClick(object sender, RoutedEventArgs e) => _action?.Invoke();
}

public static class ErrorText
{
    public static string Title(Exception error) => error switch
    {
        StreamResolveException => "No source found",
        TmdbException tmdb when tmdb.Status is System.Net.HttpStatusCode.Unauthorized => "TMDB needs a key",
        TmdbException tmdb when tmdb.Status is System.Net.HttpStatusCode.TooManyRequests => "TMDB is busy",
        TmdbException => "Could not load this",
        HttpRequestException => "No connection",
        OperationCanceledException => "Cancelled",
        _ => "Something went wrong",
    };

    public static string Describe(Exception error) => error switch
    {
        StreamResolveException => error.Message,
        TmdbException => error.Message,
        HttpRequestException => "The network request did not reach its destination. Check the connection and try again.",
        OperationCanceledException => "The request was cancelled.",
        _ => "OpenStream hit an unexpected problem. Try again, and check the crash log if it keeps happening.",
    };
}
