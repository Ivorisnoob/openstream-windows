using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace OpenStream.Helpers;

/// <summary>
/// Artwork on an Image: asked for at the size it is drawn, faded in once it arrives, and left
/// transparent over the placeholder when it fails. A recycled row drops a late image that
/// belongs to its previous item.
/// </summary>
public static class Art
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source",
        typeof(string),
        typeof(Art),
        new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty PixelsProperty = DependencyProperty.RegisterAttached(
        "Pixels",
        typeof(int),
        typeof(Art),
        new PropertyMetadata(160));

    public static string? GetSource(DependencyObject element) => (string?)element.GetValue(SourceProperty);

    public static void SetSource(DependencyObject element, string? value) => element.SetValue(SourceProperty, value);

    public static int GetPixels(DependencyObject element) => (int)element.GetValue(PixelsProperty);

    public static void SetPixels(DependencyObject element, int value) => element.SetValue(PixelsProperty, value);

    private static void OnSourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not Image image)
        {
            return;
        }

        var fades = image.RenderTransform is null;
        if (fades)
        {
            image.OpacityTransition ??= new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) };
        }

        image.Opacity = fades ? 0 : 1;
        if (args.NewValue is not string address || string.IsNullOrWhiteSpace(address))
        {
            image.Source = null;
            return;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            image.Source = null;
            return;
        }

        var pixels = Math.Max(32, GetPixels(image));
        var bitmap = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Physical,
            DecodePixelWidth = pixels * 2,
        };
        bitmap.ImageOpened += (_, _) =>
        {
            if (ReferenceEquals(image.Source, bitmap))
            {
                image.Opacity = 1;
            }
        };
        bitmap.ImageFailed += (_, _) =>
        {
            if (ReferenceEquals(image.Source, bitmap))
            {
                image.Opacity = 0;
            }
        };
        bitmap.UriSource = uri;
        image.Source = bitmap;
    }
}
