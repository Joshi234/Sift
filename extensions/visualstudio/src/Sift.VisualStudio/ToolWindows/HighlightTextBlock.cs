using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using Sift.VisualStudio.Core;

namespace Sift.VisualStudio.ToolWindows
{
    /// <summary>
    /// "123: text" with the match spans highlighted. Rebuilds its runs when <see cref="Node"/> changes
    /// (tree rows are recycled, so this must be cheap: one small run list per row).
    /// </summary>
    public sealed class HighlightTextBlock : TextBlock
    {
        private static readonly Brush MatchBackground = CreateMatchBrush();

        public static readonly DependencyProperty NodeProperty = DependencyProperty.Register(
            "Node", typeof(LineNode), typeof(HighlightTextBlock), new PropertyMetadata(null, OnNodeChanged));

        public HighlightTextBlock()
        {
            TextWrapping = TextWrapping.NoWrap;
            TextTrimming = TextTrimming.CharacterEllipsis;
        }

        public LineNode Node
        {
            get { return (LineNode)GetValue(NodeProperty); }
            set { SetValue(NodeProperty, value); }
        }

        private static Brush CreateMatchBrush()
        {
            // Translucent amber reads on both light and dark themes without touching the text colour.
            var b = new SolidColorBrush(Color.FromArgb(0x78, 0xFF, 0xB9, 0x00));
            b.Freeze();
            return b;
        }

        private static void OnNodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((HighlightTextBlock)d).Rebuild(e.NewValue as LineNode);
        }

        private void Rebuild(LineNode node)
        {
            Inlines.Clear();
            if (node == null) return;

            var prefix = new Run(node.Prefix);
            prefix.SetResourceReference(TextElement.ForegroundProperty, VsBrushes.GrayTextKey);
            Inlines.Add(prefix);

            string text = node.Text;
            int pos = 0;
            foreach (int[] span in node.Spans)
            {
                if (span == null || span.Length < 2) continue;
                int start = Math.Max(pos, Math.Min(span[0], text.Length));
                int end = Math.Max(start, Math.Min(span[1], text.Length));
                if (end <= start) continue;
                if (start > pos) Inlines.Add(new Run(text.Substring(pos, start - pos)));
                Inlines.Add(new Run(text.Substring(start, end - start)) { Background = MatchBackground, FontWeight = FontWeights.SemiBold });
                pos = end;
            }
            if (pos < text.Length) Inlines.Add(new Run(text.Substring(pos)));
        }
    }
}
