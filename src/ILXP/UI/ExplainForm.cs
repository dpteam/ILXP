using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace ILXP.UI
{
    /// <summary>
    /// Read-only viewer for a <see cref="MethodExplanation"/>: the summary, the pseudocode
    /// and the instruction-by-instruction listing in one monospace pane, with a copy button.
    /// The layout follows <see cref="HealthForm"/> so the analysis dialogs feel the same.
    /// </summary>
    internal sealed class ExplainForm : Form
    {
        private readonly TextBox text;

        /// <summary>Creates the dialog for an explanation that was already built.</summary>
        internal ExplainForm(MethodExplanation explanation)
        {
            MethodExplanation safe = explanation;
            if (safe == null)
            {
                safe = new MethodExplanation();
                safe.Title = "(no method)";
                safe.Summary = "No method was selected, so there is nothing to explain.";
                safe.Pseudocode = "// no method selected";
                safe.Lines = new List<ExplainLine>();
                safe.Observations = new List<string>();
            }

            Text = "Explain method - " + (string.IsNullOrEmpty(safe.Title) ? "?" : safe.Title);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(900, 620);
            MinimumSize = new Size(640, 420);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.Sizable;

            string content;
            try
            {
                content = safe.ToText();
            }
            catch (Exception ex)
            {
                content = "The explanation could not be rendered: " + ex.Message;
            }

            text = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9.5f),
                Dock = DockStyle.Fill,
                Text = content ?? string.Empty,
                BackColor = SystemColors.Window
            };

            // A read-only TextBox selects everything when it receives focus, which makes a
            // screenshot look like a block of highlighted text. Clear the selection as soon
            // as the dialog is shown.
            Shown += delegate
            {
                text.Select(0, 0);
            };

            Panel buttons = new Panel { Dock = DockStyle.Bottom, Height = 38 };
            Button copy = new Button
            {
                Text = "Copy",
                Location = new Point(8, 6),
                Size = new Size(90, 26)
            };
            copy.Click += delegate
            {
                try
                {
                    Clipboard.SetText(text.Text);
                }
                catch (Exception ex)
                {
                    Log.Warn("Unable to copy the method explanation.", ex);
                }
            };

            Button close = new Button
            {
                Text = "Close",
                DialogResult = DialogResult.OK,
                Location = new Point(104, 6),
                Size = new Size(90, 26)
            };

            buttons.Controls.Add(copy);
            buttons.Controls.Add(close);

            Controls.Add(text);
            Controls.Add(buttons);
            AcceptButton = close;
            CancelButton = close;
            KeyPreview = true;
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    Close();
                }
            };
        }

        /// <summary>The text currently shown in the pane (used by tests and screenshots).</summary>
        internal string CaptureText()
        {
            return text.Text;
        }

        /// <summary>Shows the dialog modally for <paramref name="explanation"/>.</summary>
        internal static void ShowFor(IWin32Window owner, MethodExplanation explanation)
        {
            using (ExplainForm form = new ExplainForm(explanation))
            {
                form.ShowDialog(owner);
            }
        }
    }
}
