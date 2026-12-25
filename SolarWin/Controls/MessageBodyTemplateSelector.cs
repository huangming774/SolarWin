using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using SolarWin.ViewModels;

namespace SolarWin.Controls;

/// <summary>Share the row chrome and instantiate only the body needed by a message.</summary>
public sealed partial class MessageBodyTemplateSelector : DataTemplateSelector, IValueConverter
{
    public DataTemplate Text { get; set; } = null!;
    public DataTemplate Media { get; set; } = null!;
    public DataTemplate Sticker { get; set; } = null!;
    public DataTemplate Forward { get; set; } = null!;
    public DataTemplate Rich { get; set; } = null!;

    protected override DataTemplate SelectTemplateCore(object item) => item switch
    {
        MessageItemViewModel message when message.HasEmbeds || message.IsVoiceMessage => Rich,
        MessageItemViewModel { HasForwardedPreview: true } => Forward,
        MessageItemViewModel { HasAttachments: true } => Media,
        MessageItemViewModel message when message.HasStickers || message.StickerPlaceholders.Count > 0 => Sticker,
        _ => Text,
    };

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);

    // A recycled ContentPresenter can select its template before x:Bind sets Content.
    // Bind the template to the same item explicitly so reuse always selects the right body.
    public object Convert(object value, Type targetType, object parameter, string language)
        => SelectTemplateCore(value);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
