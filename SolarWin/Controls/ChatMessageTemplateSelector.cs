using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SolarWin.ViewModels;

namespace SolarWin.Controls;

/// <summary>
/// Splits the chat ListView into dedicated recycle pools by sender side (Mine vs Other)
/// and immutable body archetype (plain text, single image, or rich/multi/sticker/forward).
/// Eliminates x:Load chrome thrashing and nested ContentPresenter/ItemsControl overhead on scroll.
/// </summary>
public sealed partial class ChatMessageTemplateSelector : DataTemplateSelector
{
    public DataTemplate MineText { get; set; } = null!;
    public DataTemplate OtherText { get; set; } = null!;
    public DataTemplate MineSingleImage { get; set; } = null!;
    public DataTemplate OtherSingleImage { get; set; } = null!;
    public DataTemplate MineRich { get; set; } = null!;
    public DataTemplate OtherRich { get; set; } = null!;

    protected override DataTemplate SelectTemplateCore(object item) => item switch
    {
        MessageItemViewModel { IsMine: true, IsPlainTextMessage: true } => MineText,
        MessageItemViewModel { IsMine: false, IsPlainTextMessage: true } => OtherText,
        MessageItemViewModel { IsMine: true, IsSingleImageMessage: true } => MineSingleImage,
        MessageItemViewModel { IsMine: false, IsSingleImageMessage: true } => OtherSingleImage,
        MessageItemViewModel { IsMine: true } => MineRich,
        _ => OtherRich,
    };

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
