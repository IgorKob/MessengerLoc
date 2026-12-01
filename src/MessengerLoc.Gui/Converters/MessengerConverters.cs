using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Gui.Converters;

public static class MessengerConverters
{
    public static readonly IValueConverter StatusToBrush = new FuncValueConverter<PeerStatus, IBrush>(status =>
        status switch
        {
            PeerStatus.Online => Brush.Parse("#4ADE80"),
            PeerStatus.Away => Brush.Parse("#FBBF24"),
            PeerStatus.Busy => Brush.Parse("#F87171"),
            _ => Brush.Parse("#64748B")
        });

    public static readonly IValueConverter StatusToLabel = new FuncValueConverter<PeerStatus, string>(status =>
        status switch
        {
            PeerStatus.Online => "В сети",
            PeerStatus.Away => "Отошёл",
            PeerStatus.Busy => "Не беспокоить",
            _ => "Не в сети"
        });

    public static readonly IValueConverter HexToBrush = new FuncValueConverter<string?, IBrush>(hex =>
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var color))
        {
            return new SolidColorBrush(color);
        }

        return Brush.Parse("#60A5FA");
    });

    public static readonly IValueConverter Initials = new FuncValueConverter<string?, string>(UserProfile.GetInitials);

    public static readonly IValueConverter IsOutgoingToAlignment = new FuncValueConverter<bool, HorizontalAlignment>(
        outgoing => outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left);

    public static readonly IValueConverter IsOutgoingToBubbleBrush = new FuncValueConverter<bool, IBrush>(
        outgoing => outgoing ? Brush.Parse("#23476E") : Brush.Parse("#1C212E"));

    public static readonly IValueConverter IsOutgoingToBubbleBorder = new FuncValueConverter<bool, IBrush>(
        outgoing => outgoing ? Brush.Parse("#34669A") : Brush.Parse("#2A3142"));

    public static readonly IValueConverter IsOutgoingToCornerRadius = new FuncValueConverter<bool, CornerRadius>(
        outgoing => outgoing ? new CornerRadius(16, 16, 4, 16) : new CornerRadius(16, 16, 16, 4));

    public static readonly IValueConverter DeliveryToGlyph = new FuncValueConverter<MessageDeliveryState, string>(
        state => state switch
        {
            MessageDeliveryState.Sending => "○",
            MessageDeliveryState.Sent => "✓",
            MessageDeliveryState.Delivered => "✓✓",
            MessageDeliveryState.Read => "✓✓",
            MessageDeliveryState.Failed => "!",
            _ => string.Empty
        });

    public static readonly IValueConverter DeliveryToBrush = new FuncValueConverter<MessageDeliveryState, IBrush>(
        state => state switch
        {
            MessageDeliveryState.Read => Brush.Parse("#5EEAD4"),
            MessageDeliveryState.Failed => Brush.Parse("#F87171"),
            _ => Brush.Parse("#94A3B8")
        });

    public static readonly IValueConverter ClientKindToTag = new FuncValueConverter<ClientKind, string>(
        kind => kind switch
        {
            ClientKind.Tui => "TUI",
            ClientKind.Gui => "GUI",
            _ => "LAN"
        });

    public static readonly IValueConverter BoolToSelectedBorder = new FuncValueConverter<bool, IBrush>(
        selected => selected ? Brush.Parse("#60A5FA") : Brushes.Transparent);

    public static readonly IValueConverter ZeroToFalse = new FuncValueConverter<int, bool>(v => v > 0);
}
