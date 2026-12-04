using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ILXP.Music;
using ILXP.UI;

namespace ILXP
{
    /// <summary>
    /// About box. It also hosts the little music player: the tune starts when the box
    /// opens, stops when it closes, and the logo is a water surface you can poke.
    /// </summary>
    public sealed class AboutForm : Form
    {
        private readonly WaterLogo waterLogo;
        private readonly PianoRoll pianoRoll;
        private readonly Label productLabel;
        private readonly Label versionLabel;
        private readonly Label infoLabel;
        private readonly Label copyrightLabel;
        private readonly Label hintLabel;
        private readonly Button musicButton;
        private readonly ComboBox trackCombo;
        private readonly Button anotherMusicButton;
        private readonly Button closeButton;
        private readonly ContextMenuStrip musicMenu;
        private readonly ToolTip toolTip;

        private bool suppressTrackChange;
        private bool musicRequested;
        private readonly Timer ambientTimer;
        private readonly Random ambientRandom = new Random();

        /// <summary>
        /// Adds a few ripples and advances the water simulation. Used by the
        /// <c>--screenshot</c> command to capture the effect without user input.
        /// </summary>
        internal void SimulateWaterForCapture()
        {
            waterLogo.AddDrop(waterLogo.Width / 3, waterLogo.Height / 2, 30);
            waterLogo.AddDrop(waterLogo.Width * 2 / 3, waterLogo.Height / 3, 22);
            waterLogo.AddDrop(waterLogo.Width / 2, waterLogo.Height * 2 / 3, 26);
            waterLogo.Advance(14);
            pianoRoll.SimulateForCapture(2.5);
        }

        public AboutForm()
        {
            Text = "About " + AppInfo.ProductName;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, 470);
            BackColor = SystemColors.Window;
            KeyPreview = true;

            waterLogo = new WaterLogo
            {
                Location = new Point(0, 0),
                Size = new Size(540, 150),
                Image = AppResources.CompanyLogo,
                Cursor = Cursors.Hand
            };
            waterLogo.MouseEnter += delegate { toolTip.SetToolTip(waterLogo, "Click the water..."); };

            pianoRoll = new PianoRoll
            {
                Location = new Point(0, 150),
                Size = new Size(540, 96)
            };

            productLabel = new Label
            {
                Location = new Point(16, 256),
                AutoSize = true,
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                Text = AppInfo.ProductName
            };

            versionLabel = new Label
            {
                Location = new Point(20, 286),
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Text = "Version " + AppInfo.VersionText + "  \u00B7  " + AppInfo.Description
            };

            infoLabel = new Label
            {
                Location = new Point(16, 312),
                Size = new Size(508, 34),
                Text = "Warning: This computer program is protected by copyright law and international treaties."
            };

            copyrightLabel = new Label
            {
                Location = new Point(16, 350),
                Size = new Size(508, 18),
                ForeColor = SystemColors.GrayText,
                Text = AppInfo.Copyright
            };

            hintLabel = new Label
            {
                Location = new Point(16, 372),
                AutoSize = true,
                Font = new Font("Segoe UI", 8f, FontStyle.Italic),
                ForeColor = SystemColors.GrayText,
                Text = "Tip: the logo is water. The strip beneath it is the tune, live."
            };

            musicButton = new Button
            {
                Location = new Point(16, 402),
                Size = new Size(96, 26),
                FlatStyle = FlatStyle.System,
                Text = "Music"
            };
            musicButton.Click += OnMusicToggle;

            trackCombo = new ComboBox
            {
                Location = new Point(118, 403),
                Size = new Size(248, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            trackCombo.SelectedIndexChanged += OnTrackChanged;

            anotherMusicButton = new Button
            {
                Location = new Point(372, 402),
                Size = new Size(152, 26),
                FlatStyle = FlatStyle.System,
                Text = "Another music..."
            };
            anotherMusicButton.Click += OnAnotherMusic;

            closeButton = new Button
            {
                Location = new Point(449, 440),
                Size = new Size(75, 26),
                FlatStyle = FlatStyle.System,
                Text = "Close",
                DialogResult = DialogResult.OK
            };

            musicMenu = new ContextMenuStrip();
            musicMenu.Opening += OnMusicMenuOpening;

            toolTip = new ToolTip();

            AcceptButton = closeButton;
            CancelButton = closeButton;
            Controls.Add(waterLogo);
            Controls.Add(pianoRoll);
            Controls.Add(productLabel);
            Controls.Add(versionLabel);
            Controls.Add(infoLabel);
            Controls.Add(copyrightLabel);
            Controls.Add(hintLabel);
            Controls.Add(musicButton);
            Controls.Add(trackCombo);
            Controls.Add(anotherMusicButton);
            Controls.Add(closeButton);

            Shown += OnShown;
            FormClosed += OnFormClosed;
            KeyDown += OnKeyDown;

            // Occasional ambient ripple so the water is visibly alive even without input.
            ambientTimer = new Timer { Interval = 1700 };
            ambientTimer.Tick += OnAmbientTick;
        }

        private void OnAmbientTick(object sender, EventArgs e)
        {
            if (waterLogo.Width <= 1 || waterLogo.Height <= 1)
            {
                return;
            }

            int x = ambientRandom.Next(waterLogo.Width / 6, waterLogo.Width - waterLogo.Width / 6);
            int y = ambientRandom.Next(waterLogo.Height / 4, waterLogo.Height - waterLogo.Height / 4);
            waterLogo.AddDrop(x, y, ambientRandom.Next(14, 24));
        }

        private void OnShown(object sender, EventArgs e)
        {
            PopulateTracks();
            MusicPlayer.StateChanged += OnMusicStateChanged;
            musicRequested = AppSettings.Default.MusicEnabled;
            MusicPlayer.Volume = AppSettings.Default.MusicVolume;

            MusicTrack track = MusicLibrary.Find(AppSettings.Default.MusicTrack);
            if (track == null)
            {
                track = MusicLibrary.BuiltIn.Count > 0 ? MusicLibrary.BuiltIn[0] : null;
            }
            if (track != null)
            {
                SelectTrack(track);
            }

            UpdateMusicButton();
            pianoRoll.SetPlaying(MusicPlayer.State == MusicState.Playing);
            waterLogo.Splash();
            waterLogo.Focus();
            ambientTimer.Start();
        }

        private void OnFormClosed(object sender, FormClosedEventArgs e)
        {
            ambientTimer.Stop();
            pianoRoll.SetPlaying(false);
            MusicPlayer.StateChanged -= OnMusicStateChanged;
            MusicPlayer.Pause();
            AppSettings.Default.Save();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        }

        private void PopulateTracks()
        {
            suppressTrackChange = true;
            try
            {
                trackCombo.Items.Clear();
                foreach (MusicTrack track in MusicLibrary.BuiltIn)
                {
                    trackCombo.Items.Add(track);
                }
                foreach (MusicTrack track in MusicLibrary.Imported)
                {
                    trackCombo.Items.Add(track);
                }
            }
            finally
            {
                suppressTrackChange = false;
            }

            pianoRoll.SetTrack(trackCombo.SelectedItem as MusicTrack);
        }

        private void SelectTrack(MusicTrack track)
        {
            suppressTrackChange = true;
            try
            {
                trackCombo.SelectedItem = track;
                if (trackCombo.SelectedIndex < 0)
                {
                    for (int i = 0; i < trackCombo.Items.Count; i++)
                    {
                        MusicTrack candidate = trackCombo.Items[i] as MusicTrack;
                        if (candidate != null && string.Equals(candidate.Id, track.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            trackCombo.SelectedIndex = i;
                            break;
                        }
                    }
                }
            }
            finally
            {
                suppressTrackChange = false;
            }

            AppSettings.Default.MusicTrack = track.Id;
            pianoRoll.SetTrack(track);
            if (musicRequested)
            {
                MusicPlayer.IsMuted = false;
                MusicPlayer.Play(track);
            }
        }

        private void OnTrackChanged(object sender, EventArgs e)
        {
            if (suppressTrackChange)
            {
                return;
            }

            MusicTrack track = trackCombo.SelectedItem as MusicTrack;
            if (track == null)
            {
                pianoRoll.SetTrack(null);
                return;
            }

            musicRequested = true;
            MusicPlayer.IsMuted = false;
            AppSettings.Default.MusicEnabled = true;
            SelectTrack(track);
            UpdateMusicButton();
        }

        private void OnMusicToggle(object sender, EventArgs e)
        {
            musicRequested = !musicRequested;
            AppSettings.Default.MusicEnabled = musicRequested;

            if (!musicRequested)
            {
                MusicPlayer.IsMuted = true;
            }
            else
            {
                MusicPlayer.IsMuted = false;
                MusicTrack track = trackCombo.SelectedItem as MusicTrack;
                if (track != null && MusicPlayer.CurrentTrack == null)
                {
                    MusicPlayer.Play(track);
                }
                else if (track != null)
                {
                    // Unmuting restarts the audio from the beginning, so the roll must
                    // restart with it instead of resuming from the paused position.
                    pianoRoll.SetTrack(track);
                }
            }
            UpdateMusicButton();
            pianoRoll.SetPlaying(MusicPlayer.State == MusicState.Playing);
        }

        private void OnMusicStateChanged(object sender, EventArgs e)
        {
            if (IsDisposed)
            {
                return;
            }

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new EventHandler(OnMusicStateChanged), sender, e);
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }

            UpdateMusicButton();
            pianoRoll.SetPlaying(MusicPlayer.State == MusicState.Playing);
        }

        private void UpdateMusicButton()
        {
            bool playing = musicRequested && !MusicPlayer.IsMuted && MusicPlayer.State != MusicState.Failed;
            musicButton.Text = playing ? "\u266A  Music: on" : "\u266A  Music: off";
            musicButton.Size = new Size(96, 26);
            anotherMusicButton.Enabled = true;

            switch (MusicPlayer.State)
            {
                case MusicState.Preparing:
                    toolTip.SetToolTip(musicButton, "Rendering the tune...");
                    break;
                case MusicState.Failed:
                    toolTip.SetToolTip(musicButton, "Audio playback failed (no output device?)");
                    break;
                default:
                    toolTip.SetToolTip(musicButton, playing ? "Click to mute" : "Click to play");
                    break;
            }
        }

        private void OnAnotherMusic(object sender, EventArgs e)
        {
            musicMenu.Items.Clear();

            foreach (MusicTrack track in MusicLibrary.BuiltIn)
            {
                ToolStripMenuItem item = new ToolStripMenuItem(track.DisplayName);
                item.Tag = track;
                item.Checked = trackCombo.SelectedItem == track;
                item.Click += OnMenuTrackClick;
                musicMenu.Items.Add(item);
            }

            if (MusicLibrary.Imported.Count > 0)
            {
                musicMenu.Items.Add(new ToolStripSeparator());
                foreach (MusicTrack track in MusicLibrary.Imported)
                {
                    ToolStripMenuItem item = new ToolStripMenuItem(track.DisplayName);
                    item.Tag = track;
                    item.Checked = trackCombo.SelectedItem == track;
                    item.Click += OnMenuTrackClick;
                    musicMenu.Items.Add(item);
                }
            }

            musicMenu.Items.Add(new ToolStripSeparator());
            musicMenu.Items.Add(new ToolStripMenuItem("Load MIDI file...", null, OnLoadMidi));
            musicMenu.Items.Add(new ToolStripMenuItem("Load music TXT...", null, OnLoadMusicText));
            musicMenu.Items.Add(new ToolStripMenuItem("Save current tune as MIDI...", null, OnSaveMidi));
            musicMenu.Items.Add(new ToolStripMenuItem("Save current tune as WAV...", null, OnSaveWav));
            musicMenu.Items.Add(new ToolStripMenuItem("Save current tune as TXT...", null, OnSaveMusicText));

            musicMenu.Show(anotherMusicButton, new Point(0, anotherMusicButton.Height));
        }

        private void OnMusicMenuOpening(object sender, CancelEventArgs e)
        {
            if (MusicLibrary.BuiltIn.Count == 0 && MusicLibrary.Imported.Count == 0)
            {
                e.Cancel = true;
            }
        }

        private void OnMenuTrackClick(object sender, EventArgs e)
        {
            ToolStripMenuItem item = sender as ToolStripMenuItem;
            MusicTrack track = item == null ? null : item.Tag as MusicTrack;
            if (track == null)
            {
                return;
            }

            musicRequested = true;
            MusicPlayer.IsMuted = false;
            AppSettings.Default.MusicEnabled = true;
            SelectTrack(track);
            UpdateMusicButton();
        }

        private void OnLoadMidi(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Load a MIDI file";
                dialog.Filter = "MIDI files (*.mid;*.midi)|*.mid;*.midi|All files (*.*)|*.*";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    MusicTrack track = MusicLibrary.ImportMidi(dialog.FileName);
                    PopulateTracks();
                    musicRequested = true;
                    MusicPlayer.IsMuted = false;
                    AppSettings.Default.MusicEnabled = true;
                    SelectTrack(track);
                    UpdateMusicButton();
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to load the MIDI file.", ex);
                    MessageBox.Show(this, ex.Message, "MIDI import", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void OnLoadMusicText(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Load a music text file";
                dialog.Filter = "Music text (*.txt)|*.txt|All files (*.*)|*.*";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    MusicTrack track = MusicLibrary.ImportText(dialog.FileName);
                    PopulateTracks();
                    musicRequested = true;
                    MusicPlayer.IsMuted = false;
                    AppSettings.Default.MusicEnabled = true;
                    SelectTrack(track);
                    UpdateMusicButton();
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to load the music text file.", ex);
                    MessageBox.Show(this, ex.Message, "Music import", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void OnSaveMidi(object sender, EventArgs e)
        {
            MusicTrack track = trackCombo.SelectedItem as MusicTrack;
            if (track == null)
            {
                return;
            }

            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Save the tune as MIDI";
                dialog.Filter = "MIDI files (*.mid)|*.mid";
                dialog.FileName = SanitizeFileName(track.DisplayName) + ".mid";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    MusicLibrary.ExportMidi(track, dialog.FileName);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to export the tune.", ex);
                    MessageBox.Show(this, ex.Message, "MIDI export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void OnSaveWav(object sender, EventArgs e)
        {
            MusicTrack track = trackCombo.SelectedItem as MusicTrack;
            if (track == null)
            {
                return;
            }

            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Render the tune to WAV";
                dialog.Filter = "Wave audio (*.wav)|*.wav";
                dialog.FileName = SanitizeFileName(track.DisplayName) + ".wav";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                Cursor previous = Cursor;
                Cursor = Cursors.WaitCursor;
                try
                {
                    MusicLibrary.ExportWav(track, dialog.FileName, AppSettings.Default.MusicVolume);
                    MessageBox.Show(this, "Rendered to " + dialog.FileName, AppInfo.ProductName,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to render the tune to WAV.", ex);
                    MessageBox.Show(this, ex.Message, "WAV export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    Cursor = previous;
                }
            }
        }

        private void OnSaveMusicText(object sender, EventArgs e)
        {
            MusicTrack track = trackCombo.SelectedItem as MusicTrack;
            if (track == null)
            {
                return;
            }

            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Save the tune as text";
                dialog.Filter = "Music text (*.txt)|*.txt";
                dialog.FileName = SanitizeFileName(track.DisplayName) + ".txt";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    MusicLibrary.ExportText(track, dialog.FileName);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to save the tune as text.", ex);
                    MessageBox.Show(this, ex.Message, "Text export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "tune";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            System.Text.StringBuilder text = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
            {
                text.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            return text.ToString();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                toolTip.Dispose();
                musicMenu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
