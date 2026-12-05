using System;
using System.Windows;
using System.Windows.Markup;
using GameTuner.Core;

namespace GameTuner.App;

/// <summary>XAML text in both languages: <c>{l:T Ar='...', En='...'}</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string ar, string en) { Ar = ar; En = en; }

    [ConstructorArgument("ar")] public string Ar { get; set; } = "";
    [ConstructorArgument("en")] public string En { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Ar, En);
}

/// <summary>Right-to-left for Arabic, left-to-right for English: <c>FlowDirection="{l:Dir}"</c>.</summary>
[MarkupExtensionReturnType(typeof(FlowDirection))]
public sealed class DirExtension : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        L.En ? FlowDirection.LeftToRight : FlowDirection.RightToLeft;
}

/// <summary>Text alignment that follows the reading direction (for left-to-right blocks such as file paths and values).</summary>
[MarkupExtensionReturnType(typeof(TextAlignment))]
public sealed class AlignExtension : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        L.En ? TextAlignment.Left : TextAlignment.Right;
}
