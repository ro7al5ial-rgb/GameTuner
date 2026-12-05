using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using GameTuner.Core;

namespace GameTuner.App;

/// <summary>
/// The sections of a game's page (suggested changes, tier, FPS, driver, ...) as cards the player can fold and drag into a new order.
/// Each child of DSections is wrapped once at startup; the order and the folded ones are kept in the profile.
/// A card hides itself whenever its content is hidden (e.g. the driver box on a non-NVIDIA PC).
/// Header: click = fold / unfold, drag = move.
/// Animation: the dragged card lifts and follows the mouse, the others slide out of its way (FLIP: they jump to their new
/// layout slot and a render offset is animated from where they were back to zero), and folding slides the body open / shut.
/// </summary>
public partial class MainWindow
{
    private static readonly string[] DefaultSectionOrder = ["changes", "tier", "fps", "gpu", "cpu", "driver", "saves", "history", "overrides", "blocked", "backups", "ai", "files"];

    private static readonly Duration SlideTime = TimeSpan.FromMilliseconds(220);
    private static readonly Duration FoldTime = TimeSpan.FromMilliseconds(200);
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    private sealed record Section(string Key, Border Card, Border Body, Button Toggle, RotateTransform Arrow);
    private readonly Dictionary<string, Section> _sections = [];

    private Section? _dragSec;
    private Point _dragStart;
    private double _grab;      // mouse distance from the dragged card's top
    private bool _dragging;

    private static string SectionTitle(string key) => key switch
    {
        "changes" => L.T("التعديلات المقترحة", "Suggested changes"),
        "tier" => L.T("فئة اللعبة", "Game tier"),
        "fps" => L.T("الإطارات (FPS)", "Frame rate (FPS)"),
        "driver" => L.T("إعدادات كرت الشاشة لهذه اللعبة", "Graphics driver settings for this game"),
        "overrides" => L.T("اختياراتك في هذه اللعبة", "Your choices in this game"),
        "blocked" => L.T("تعديلات محظورة", "Blocked changes"),
        "backups" => L.T("النسخ الاحتياطية", "Backups"),
        "files" => L.T("ملفات الإعدادات", "Settings files"),
        "gpu" => L.T("كرت الشاشة لهذه اللعبة", "Graphics card for this game"),
        "cpu" => L.T("أنوية المعالج (CPU) لهذه اللعبة", "CPU cores for this game"),
        "saves" => L.T("نسخ ملفات الحفظ", "Save game backups"),
        "history" => L.T("سجل التعديلات", "Change history"),
        "ai" => L.T("ربط الإعدادات بالذكاء الاصطناعي", "AI settings mapping"),
        _ => key,
    };

    private void BuildSections()
    {
        var contents = DSections.Children.OfType<FrameworkElement>().ToList();
        DSections.Children.Clear();
        foreach (var content in contents)
        {
            var key = (string)content.Tag;
            var grip = new TextBlock
            {
                Text = "⋮⋮", FontSize = 14, Foreground = (Brush)FindResource("Muted"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
            };
            var title = new TextBlock
            {
                Text = SectionTitle(key), FontSize = 15.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            };
            if (key == "blocked") title.Foreground = (Brush)FindResource("Warn");

            // one arrow, turned: ▾ open, a quarter turn when folded (mirrors on its own in right-to-left)
            var arrow = new RotateTransform();
            var toggle = new Button
            {
                Content = new TextBlock { Text = "▾", RenderTransform = arrow, RenderTransformOrigin = new Point(0.5, 0.5) },
                ToolTip = L.T("تصغير / تكبير", "Collapse / expand"), Style = (Style)FindResource("Ghost"),
                Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(4, 0, 0, 0), FontSize = 11, MinWidth = 30,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var header = new DockPanel
            {
                Background = Brushes.Transparent, Cursor = Cursors.SizeAll,
                ToolTip = L.T("اسحب لتغيير الترتيب، واضغط للتصغير أو التكبير", "Drag to reorder, click to collapse or expand"),
            };
            DockPanel.SetDock(toggle, Dock.Right);
            DockPanel.SetDock(grip, Dock.Left);
            header.Children.Add(toggle);
            header.Children.Add(grip);
            header.Children.Add(title);

            var body = new Border { Margin = new Thickness(0, 10, 0, 2), Child = content, ClipToBounds = true };
            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(body);
            var card = new Border
            {
                Tag = key, Child = stack, Background = (Brush)FindResource("Card"),
                BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 10),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } },
            };
            // the card follows its content: hidden content (no NVIDIA, nothing blocked...) hides the whole card
            card.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = content });

            var s = new Section(key, card, body, toggle, arrow);
            _sections[key] = s;
            toggle.Click += (_, _) => ToggleSection(s);
            header.MouseLeftButtonDown += (_, e) => DragBegin(s, e);
            SetCollapsed(s, _svc.Profile.CollapsedSections.Contains(key), animate: false);
            DSections.Children.Add(card);
        }
        // the panel (not the header) holds the mouse: the dragged card leaves and re-enters the panel while moving
        DSections.MouseMove += (_, e) => DragMove(e);
        DSections.MouseLeftButtonUp += (_, _) => DragEnd();
        DSections.LostMouseCapture += (_, _) => DragReset();
        OrderSections(_svc.Profile.SectionOrder);
    }

    private static ScaleTransform ScaleOf(Border card) => (ScaleTransform)((TransformGroup)card.RenderTransform).Children[0];
    private static TranslateTransform ShiftOf(Border card) => (TranslateTransform)((TransformGroup)card.RenderTransform).Children[1];

    /// <summary>Where the layout put the card (ignores the animated offset).</summary>
    private static double SlotTop(Border card) => VisualTreeHelper.GetOffset(card).Y;

    private static void Animate(IAnimatable target, DependencyProperty prop, double to, Duration time, Action? done = null, double? from = null)
    {
        var a = new DoubleAnimation(to, time) { EasingFunction = Ease };
        if (from is not null) a.From = from;
        if (done is not null) a.Completed += (_, _) => done();
        target.BeginAnimation(prop, a);
    }

    // ---------- fold / unfold ----------

    private void SetCollapsed(Section s, bool collapsed, bool animate)
    {
        Animate(s.Arrow, RotateTransform.AngleProperty, collapsed ? -90 : 0, animate ? FoldTime : TimeSpan.Zero);
        var body = s.Body;
        body.BeginAnimation(HeightProperty, null);
        body.BeginAnimation(OpacityProperty, null);
        body.Height = double.NaN;

        if (!animate || s.Card.Visibility != Visibility.Visible || s.Card.ActualWidth <= 0)
        {
            body.Opacity = 1;
            body.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        if (collapsed)
        {
            double from = body.ActualHeight;
            Animate(body, OpacityProperty, 0, FoldTime);
            Animate(body, HeightProperty, 0, FoldTime, from: from, done: () =>
            {
                if (!_svc.Profile.CollapsedSections.Contains(s.Key)) return; // unfolded again mid-way
                body.Visibility = Visibility.Collapsed;
                body.BeginAnimation(HeightProperty, null);
                body.BeginAnimation(OpacityProperty, null);
                body.Height = double.NaN;
                body.Opacity = 1;
            });
        }
        else
        {
            body.Visibility = Visibility.Visible;
            body.Measure(new Size(s.Card.ActualWidth - 30, double.PositiveInfinity));
            double to = body.DesiredSize.Height - body.Margin.Top - body.Margin.Bottom;
            Animate(body, OpacityProperty, 1, FoldTime, from: 0);
            Animate(body, HeightProperty, to, FoldTime, from: 0, done: () =>
            {
                if (_svc.Profile.CollapsedSections.Contains(s.Key)) return;
                body.BeginAnimation(HeightProperty, null); // hand the height back to the layout
                body.Height = double.NaN;
            });
        }
    }

    private void ToggleSection(Section s)
    {
        bool collapse = !_svc.Profile.CollapsedSections.Contains(s.Key);
        var list = _svc.Profile.CollapsedSections;
        list.Remove(s.Key);
        if (collapse) list.Add(s.Key);
        SetCollapsed(s, collapse, animate: true);
        _svc.SaveProfile();
    }

    // ---------- drag to reorder ----------

    private void DragBegin(Section s, MouseButtonEventArgs e)
    {
        _dragSec = s;
        _dragStart = e.GetPosition(DSections);
        _grab = _dragStart.Y - SlotTop(s.Card);
        _dragging = false;
        DSections.CaptureMouse();
        e.Handled = true;
    }

    private void DragMove(MouseEventArgs e)
    {
        if (_dragSec is null || e.LeftButton != MouseButtonState.Pressed) return;
        var card = _dragSec.Card;
        var pos = e.GetPosition(DSections);
        if (!_dragging)
        {
            if (Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
            _dragging = true;
            Panel.SetZIndex(card, 10);
            card.BorderBrush = (Brush)FindResource("Accent");
            card.Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Opacity = Theme.CardShadowOpacity, Color = Theme.CardShadow, Direction = 270 };
            var sc = ScaleOf(card);
            Animate(sc, ScaleTransform.ScaleXProperty, 1.02, SlideTime);
            Animate(sc, ScaleTransform.ScaleYProperty, 1.02, SlideTime);
        }

        // the dragged card goes right after the last shown card whose middle is above the mouse
        var others = DSections.Children.OfType<Border>().Where(c => c != card).ToList();
        int insertAt = 0;
        for (int k = 0; k < others.Count; k++)
        {
            var c = others[k];
            if (c.Visibility != Visibility.Visible) continue;
            if (SlotTop(c) + c.ActualHeight / 2 < pos.Y) insertAt = k + 1;
        }
        if (DSections.Children.IndexOf(card) != insertAt)
        {
            // FLIP: remember where everyone is on screen, move, then slide them from there to their new slot
            var before = others.ToDictionary(c => c, c => SlotTop(c) + ShiftOf(c).Y);
            DSections.Children.Remove(card);
            DSections.Children.Insert(insertAt, card);
            DSections.UpdateLayout();
            foreach (var (c, was) in before)
            {
                double delta = was - SlotTop(c);
                if (Math.Abs(delta) < 0.5) continue;
                Animate(ShiftOf(c), TranslateTransform.YProperty, 0, SlideTime, from: delta);
            }
        }

        // the dragged card sticks to the mouse
        var shift = ShiftOf(card);
        shift.BeginAnimation(TranslateTransform.YProperty, null);
        shift.Y = pos.Y - _grab - SlotTop(card);

        // near the top / bottom of the page: scroll so far-away sections can be reached
        var y = e.GetPosition(Details).Y;
        if (y < 40) Details.ScrollToVerticalOffset(Details.VerticalOffset - 12);
        else if (y > Details.ActualHeight - 40) Details.ScrollToVerticalOffset(Details.VerticalOffset + 12);
    }

    private void DragEnd()
    {
        var s = _dragSec;
        bool moved = _dragging;
        if (s is null) return;
        DSections.ReleaseMouseCapture(); // raises LostMouseCapture -> DragReset (which lands the card)
        if (moved)
        {
            _svc.Profile.SectionOrder = DSections.Children.OfType<Border>().Select(c => (string)c.Tag).ToList();
            _svc.SaveProfile();
        }
        else ToggleSection(s); // a plain click on the header folds / unfolds
    }

    /// <summary>Lands the dragged card: it glides into its slot, shrinks back and loses the shadow.</summary>
    private void DragReset()
    {
        var s = _dragSec;
        bool was = _dragging;
        _dragSec = null;
        _dragging = false;
        if (s is null || !was) return;
        var card = s.Card;
        card.BorderBrush = (Brush)FindResource("Line");
        var sc = ScaleOf(card);
        Animate(sc, ScaleTransform.ScaleXProperty, 1, SlideTime);
        Animate(sc, ScaleTransform.ScaleYProperty, 1, SlideTime);
        Animate(ShiftOf(card), TranslateTransform.YProperty, 0, SlideTime, () =>
        {
            if (_dragSec?.Card == card) return; // picked up again meanwhile
            card.Effect = null;
            Panel.SetZIndex(card, 0);
        });
    }

    private void OrderSections(IEnumerable<string> saved)
    {
        var order = saved.Concat(DefaultSectionOrder).Distinct().ToList();
        var cards = DSections.Children.OfType<Border>()
            .OrderBy(c => order.IndexOf((string)c.Tag) is var n && n >= 0 ? n : int.MaxValue).ToList();
        DSections.Children.Clear();
        foreach (var c in cards) DSections.Children.Add(c);
    }

    private void SectionsReset_Click(object sender, RoutedEventArgs e)
    {
        var before = DSections.Children.OfType<Border>().ToDictionary(c => c, c => SlotTop(c));
        _svc.Profile.SectionOrder.Clear();
        _svc.Profile.CollapsedSections.Clear();
        _svc.SaveProfile();
        foreach (var s in _sections.Values) SetCollapsed(s, false, animate: false);
        OrderSections([]);
        DSections.UpdateLayout();
        foreach (var (c, was) in before)
            if (c.Visibility == Visibility.Visible && Math.Abs(was - SlotTop(c)) > 0.5)
                Animate(ShiftOf(c), TranslateTransform.YProperty, 0, SlideTime, from: was - SlotTop(c));
        SetStatus(L.T("رجعت الأقسام لترتيبها الافتراضي", "Sections are back to the default layout"));
    }
}
