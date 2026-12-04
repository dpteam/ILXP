using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using ILXP.Music;

namespace ILXP.UI
{
    /// <summary>
    /// Piano-roll strip that scrolls the currently playing tune from right to left.
    /// Notes are flattened once per track from the MIDI-as-text representation; painting
    /// only walks that cached list, so a 30 fps redraw does not allocate.
    /// </summary>
    internal sealed class PianoRoll : Control
    {
        private const int FrameInterval = 33;
        private const int KeyboardWidth = 26;
        private const double VisibleSeconds = 6.0;
        private const double LookAheadSeconds = 1.5;
        private const int PitchMargin = 3;
        private const int MinPitchSpan = 12;
        private const int MinNoteHeight = 3;
        private const int TrailWidth = 72;

        /// <summary>One flattened note, in seconds relative to the start of the tune.</summary>
        private sealed class RollNote
        {
            public double Start;
            public double Length;
            public int Pitch;
            public int Channel;
            public int Velocity;
        }

        /// <summary>A note-on that has not been matched by a note-off yet.</summary>
        private sealed class PendingNote
        {
            public double Start;
            public int Velocity;
        }

        /// <summary>
        /// Per-channel note colours. The first four are deliberately far apart in hue and
        /// high in luminance so they read on the dark strip even at a few pixels tall.
        /// </summary>
        private static readonly Color[] ChannelPalette =
        {
            Color.FromArgb(112, 232, 255), // 0 cyan
            Color.FromArgb(255, 214, 84),  // 1 amber
            Color.FromArgb(255, 108, 190), // 2 magenta
            Color.FromArgb(132, 255, 150), // 3 green
            Color.FromArgb(255, 148, 88),  // 4 orange
            Color.FromArgb(168, 182, 255), // 5 periwinkle
            Color.FromArgb(206, 142, 255), // 6 violet
            Color.FromArgb(110, 255, 226)  // 7 aqua
        };

        private readonly Timer timer;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly List<RollNote> notes = new List<RollNote>();
        private readonly Font hintFont;
        private readonly StringFormat hintFormat;
        private readonly SolidBrush backgroundBrush;
        private readonly SolidBrush blackRowBrush;
        private readonly SolidBrush keyboardBrush;
        private readonly SolidBrush blackKeyBrush;
        private readonly SolidBrush hintBrush;
        private readonly SolidBrush highlightBrush;
        private readonly SolidBrush[] noteBrushes;
        private readonly SolidBrush[] ghostBrushes;
        private readonly Pen rowPen;
        private readonly Pen gridPen;
        private readonly Pen barPen;
        private readonly Pen keyEdgePen;
        private readonly Pen playheadGlowPen;
        private readonly Pen playheadPen;

        // Cached per size, recreated only on resize: the trail gradient, and the clip that
        // keeps it off the keyboard. Both are touched from OnPaint, so they must be stable.
        private LinearGradientBrush trailBrush;
        private int trailBrushHeight = -1;
        private Region rollClip;
        private int rollClipWidth = -1;
        private int rollClipHeight = -1;

        private bool playing;
        private bool hasNotes;
        private bool useCaptureTime;
        private double captureTime;
        private double elapsedBase;
        private double sequenceDuration;
        private double beatSeconds = 0.5;
        private int lowPitch = 36;
        private int highPitch = 84;
        private string hintText = "no tune";

        public PianoRoll()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(12, 24, 38);

            hintFont = new Font("Segoe UI", 8.5f, FontStyle.Italic);
            hintFormat = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter
            };

            backgroundBrush = new SolidBrush(Color.FromArgb(12, 24, 38));
            blackRowBrush = new SolidBrush(Color.FromArgb(18, 33, 49));
            keyboardBrush = new SolidBrush(Color.FromArgb(222, 230, 238));
            blackKeyBrush = new SolidBrush(Color.FromArgb(26, 34, 46));
            hintBrush = new SolidBrush(Color.FromArgb(126, 156, 178));
            highlightBrush = new SolidBrush(Color.FromArgb(105, 255, 255, 255));

            noteBrushes = new SolidBrush[ChannelPalette.Length];
            ghostBrushes = new SolidBrush[ChannelPalette.Length];
            for (int i = 0; i < ChannelPalette.Length; i++)
            {
                noteBrushes[i] = new SolidBrush(ChannelPalette[i]);
                // Ghosts are deliberately faint: a paused strip must not read as playing.
                ghostBrushes[i] = new SolidBrush(Color.FromArgb(52, ChannelPalette[i]));
            }

            // The grid sits below the notes in the visual hierarchy: both the horizontal
            // key lines and the beat grid are only a few steps above the background.
            rowPen = new Pen(Color.FromArgb(16, 30, 45));
            gridPen = new Pen(Color.FromArgb(21, 41, 60));
            barPen = new Pen(Color.FromArgb(32, 62, 88));
            keyEdgePen = new Pen(Color.FromArgb(64, 86, 108));
            playheadGlowPen = new Pen(Color.FromArgb(110, 255, 226, 150), 3f);
            playheadPen = new Pen(Color.FromArgb(255, 244, 214));

            timer = new Timer { Interval = FrameInterval };
            timer.Tick += OnTick;
        }

        /// <summary>
        /// Selects the tune to visualise. Passing <c>null</c> (or a track without text)
        /// puts the roll into its idle "no tune" state. The playhead restarts at zero.
        /// </summary>
        internal void SetTrack(MusicTrack track)
        {
            useCaptureTime = false;
            notes.Clear();
            hasNotes = false;
            sequenceDuration = 0;
            elapsedBase = 0;
            clock.Reset();
            if (playing)
            {
                clock.Start();
            }

            if (track == null || string.IsNullOrEmpty(track.Text))
            {
                hintText = "no tune";
                Invalidate();
                return;
            }

            MidiSequence sequence;
            try
            {
                sequence = MidiTextFormat.Parse(track.Text);
            }
            catch (Exception ex)
            {
                // A broken tune must never take the About box down with it.
                Log.Warn("Unable to parse the tune for the piano roll.", ex);
                hintText = "no tune";
                Invalidate();
                return;
            }

            Flatten(sequence);
            if (playing && hasNotes && Visible)
            {
                timer.Start();
            }
            Invalidate();
        }

        /// <summary>Starts or stops the animation clock without moving the playhead.</summary>
        internal void SetPlaying(bool playing)
        {
            if (this.playing == playing)
            {
                return;
            }

            if (playing)
            {
                // Live playback takes over from a capture frame, so the strip starts moving
                // from the same position instead of staying frozen.
                useCaptureTime = false;
                this.playing = true;
                clock.Start();
                if (Visible && hasNotes)
                {
                    timer.Start();
                }
                Invalidate();
            }
            else
            {
                double now = CurrentSeconds();
                clock.Reset();
                elapsedBase = now;
                this.playing = false;
                timer.Stop();
                Invalidate();
            }
        }

        /// <summary>
        /// Places the playhead at <paramref name="seconds"/> and paints immediately.
        /// Used by the <c>--screenshot</c> command so the capture is deterministic: the
        /// override stays in place until the next <see cref="SetTrack"/> or
        /// <see cref="SetPlaying"/>, so a late music state change cannot move the frame
        /// between this call and the capture.
        /// </summary>
        internal void SimulateForCapture(double seconds)
        {
            if (seconds < 0 || double.IsNaN(seconds))
            {
                seconds = 0;
            }
            if (sequenceDuration > 0.05)
            {
                seconds = seconds % sequenceDuration;
            }

            useCaptureTime = true;
            captureTime = seconds;
            // Keep the resume point in sync so a later SetPlaying(true) continues from here.
            elapsedBase = seconds;
            clock.Reset();
            timer.Stop();
            Invalidate();
            Update();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                timer.Stop();
            }
            else if (playing && hasNotes)
            {
                timer.Start();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics graphics = e.Graphics;
            int width = Width;
            int height = Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            graphics.FillRectangle(backgroundBrush, 0, 0, width, height);
            int rollLeft = KeyboardWidth;
            int rollWidth = width - rollLeft;
            if (rollWidth < 4 || height < 8)
            {
                return;
            }

            double now = CurrentSeconds();
            // The strip shows a fixed six second window. Until the playhead reaches the
            // right-hand side the window is pinned at zero, so the tune starts with the
            // playhead sweeping across a full strip instead of half an empty one.
            double windowStart = now + LookAheadSeconds - VisibleSeconds;
            if (windowStart < 0)
            {
                windowStart = 0;
            }
            double windowEnd = windowStart + VisibleSeconds;
            int pitchCount = highPitch - lowPitch + 1;
            float rowHeight = (float)height / pitchCount;
            bool idle = !hasNotes || (!playing && now <= 0.001);

            DrawRows(graphics, rollLeft, rollWidth, height, rowHeight);
            DrawKeyboard(graphics, height, rowHeight);
            DrawGrid(graphics, rollLeft, rollWidth, height, windowStart, windowEnd);

            // The trail goes under the notes: it hints at motion without dimming them.
            if (hasNotes)
            {
                DrawTrail(graphics, rollLeft, rollWidth, height, now, windowStart);
                DrawNotes(graphics, rollLeft, rollWidth, height, rowHeight, windowStart, windowEnd, idle);
            }

            // With no tune loaded there is nothing to point at, so no playhead is drawn:
            // the strip must read as clearly empty rather than as a tune at position zero.
            if (hasNotes)
            {
                DrawPlayhead(graphics, rollLeft, rollWidth, height, now, windowStart);
            }

            if (idle)
            {
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                graphics.DrawString(hintText, hintFont, hintBrush,
                    new RectangleF(rollLeft, 0, rollWidth, height), hintFormat);
            }
        }

        /// <summary>Subtle horizontal rows; black-key rows are shaded a little darker.</summary>
        private void DrawRows(Graphics graphics, int rollLeft, int rollWidth, int height, float rowHeight)
        {
            // On a dense, full-range tune one line per semitone turns into moire; there the
            // lines are reduced to octave guides (every C) instead.
            bool shadeBlackRows = rowHeight >= 3f;
            bool semitoneLines = rowHeight >= 2.5f;
            for (int pitch = lowPitch; pitch <= highPitch; pitch++)
            {
                float top = height - (pitch - lowPitch + 1) * rowHeight;
                if (shadeBlackRows && IsBlackKey(pitch))
                {
                    graphics.FillRectangle(blackRowBrush, rollLeft, top, rollWidth, rowHeight);
                }
                if (semitoneLines || pitch % 12 == 0)
                {
                    graphics.DrawLine(rowPen, rollLeft, top, rollLeft + rollWidth, top);
                }
            }
        }

        /// <summary>The little keyboard on the left edge of the strip.</summary>
        private void DrawKeyboard(Graphics graphics, int height, float rowHeight)
        {
            int blackWidth = KeyboardWidth * 5 / 8;
            for (int pitch = lowPitch; pitch <= highPitch; pitch++)
            {
                float top = height - (pitch - lowPitch + 1) * rowHeight;
                graphics.FillRectangle(keyboardBrush, 0, top, KeyboardWidth, rowHeight);
                if (IsBlackKey(pitch))
                {
                    graphics.FillRectangle(blackKeyBrush, 0, top, blackWidth, rowHeight);
                }
            }
            graphics.DrawLine(keyEdgePen, KeyboardWidth - 1, 0, KeyboardWidth - 1, height);
        }

        /// <summary>Beat and bar lines; bars are assumed to be four beats (4/4).</summary>
        private void DrawGrid(Graphics graphics, int rollLeft, int rollWidth, int height,
            double windowStart, double windowEnd)
        {
            if (beatSeconds <= 0.001)
            {
                return;
            }

            // Very fast tempos would otherwise draw a solid wall of lines, so dense tunes
            // fall back to bar lines only.
            double step = beatSeconds;
            int beatsPerBar = 4;
            if (VisibleSeconds / beatSeconds > 40.0)
            {
                step = beatSeconds * 4.0;
                beatsPerBar = 1;
            }

            long first = (long)Math.Floor(windowStart / step);
            if (first < 0)
            {
                first = 0;
            }

            for (long index = first; index < first + 512; index++)
            {
                double time = index * step;
                if (time > windowEnd)
                {
                    break;
                }

                int x = rollLeft + (int)Math.Round((time - windowStart) / VisibleSeconds * rollWidth);
                if (x < rollLeft || x >= rollLeft + rollWidth)
                {
                    continue;
                }

                bool bar = beatsPerBar == 1 || (index % beatsPerBar) == 0;
                graphics.DrawLine(bar ? barPen : gridPen, x, 0, x, height);
            }
        }

        private void DrawNotes(Graphics graphics, int rollLeft, int rollWidth, int height,
            float rowHeight, double windowStart, double windowEnd, bool idle)
        {
            SolidBrush[] palette = idle ? ghostBrushes : noteBrushes;
            // A semitone row can be barely a pixel tall on a wide pitch range; the floor
            // keeps every note visible even though neighbours may then touch.
            int noteHeight = (int)Math.Round(rowHeight) - 1;
            if (noteHeight < MinNoteHeight)
            {
                noteHeight = MinNoteHeight;
            }
            bool drawHighlight = !idle;
            int rollRight = rollLeft + rollWidth;

            for (int i = 0; i < notes.Count; i++)
            {
                RollNote note = notes[i];
                if (note.Start > windowEnd)
                {
                    break;
                }

                double noteEnd = note.Start + note.Length;
                if (noteEnd < windowStart)
                {
                    continue;
                }

                // Clamp to the strip instead of using a clipping region: notes that start
                // before the window are drawn from the left edge, which needs no Region.
                double visibleStart = note.Start < windowStart ? windowStart : note.Start;
                double visibleEnd = noteEnd > windowEnd ? windowEnd : noteEnd;

                int x1 = rollLeft + (int)Math.Round((visibleStart - windowStart) / VisibleSeconds * rollWidth);
                int x2 = rollLeft + (int)Math.Round((visibleEnd - windowStart) / VisibleSeconds * rollWidth);
                if (x1 < rollLeft)
                {
                    x1 = rollLeft;
                }
                if (x2 > rollRight)
                {
                    x2 = rollRight;
                }
                if (x2 - x1 < 2)
                {
                    // Staccato notes would otherwise collapse to nothing on screen.
                    x2 = x1 + 2;
                    if (x2 > rollRight)
                    {
                        x2 = rollRight;
                        x1 = x2 - 2;
                    }
                }
                if (x2 <= x1)
                {
                    continue;
                }

                int top = (int)Math.Round(height - (note.Pitch - lowPitch + 1) * rowHeight);
                if (rowHeight >= 4)
                {
                    top++;
                }
                graphics.FillRectangle(palette[note.Channel % palette.Length], x1, top, x2 - x1, noteHeight);
                if (drawHighlight)
                {
                    // A one pixel highlight along the top edge reads as a rounded, lit key.
                    graphics.FillRectangle(highlightBrush, x1, top, x2 - x1, 1);
                }
            }
        }

        /// <summary>Faint warm gradient behind the playhead, so direction reads in a still frame.</summary>
        private void DrawTrail(Graphics graphics, int rollLeft, int rollWidth, int height,
            double now, double windowStart)
        {
            int x = rollLeft + (int)Math.Round((now - windowStart) / VisibleSeconds * rollWidth);
            if (x <= rollLeft || x > rollLeft + rollWidth)
            {
                return;
            }

            EnsureTrailBrush(height);
            EnsureRollClip(rollLeft, rollWidth, height);
            if (trailBrush == null || rollClip == null)
            {
                return;
            }

            graphics.SetClip(rollClip, CombineMode.Replace);
            try
            {
                graphics.TranslateTransform(x - TrailWidth, 0f);
                graphics.FillRectangle(trailBrush, 0, 0, TrailWidth, height);
            }
            finally
            {
                graphics.ResetTransform();
                // Rectangle is a struct, so restoring the clip allocates nothing.
                graphics.SetClip(new Rectangle(0, 0, rollLeft + rollWidth, height));
            }
        }

        private void DrawPlayhead(Graphics graphics, int rollLeft, int rollWidth, int height,
            double now, double windowStart)
        {
            int x = rollLeft + (int)Math.Round((now - windowStart) / VisibleSeconds * rollWidth);
            if (x < rollLeft || x >= rollLeft + rollWidth)
            {
                return;
            }

            graphics.DrawLine(playheadGlowPen, x, 0, x, height);
            graphics.DrawLine(playheadPen, x, 0, x, height);
        }

        /// <summary>
        /// Builds the trail gradient for the current height. Called from <see cref="OnPaint"/>
        /// but only allocates when the control was resized.
        /// </summary>
        private void EnsureTrailBrush(int height)
        {
            if (trailBrush != null && trailBrushHeight == height)
            {
                return;
            }

            if (trailBrush != null)
            {
                trailBrush.Dispose();
                trailBrush = null;
            }

            trailBrushHeight = height;
            if (height <= 0)
            {
                return;
            }

            trailBrush = new LinearGradientBrush(
                new Rectangle(0, 0, TrailWidth, height),
                Color.FromArgb(0, 255, 226, 150),
                Color.FromArgb(46, 255, 226, 150),
                LinearGradientMode.Horizontal);

            // Transparent, then a long soft shoulder, then the glow right next to the head.
            ColorBlend blend = new ColorBlend(3);
            blend.Colors = new[]
            {
                Color.FromArgb(0, 255, 226, 150),
                Color.FromArgb(10, 255, 226, 150),
                Color.FromArgb(46, 255, 226, 150)
            };
            blend.Positions = new[] { 0f, 0.6f, 1f };
            trailBrush.InterpolationColors = blend;
        }

        /// <summary>Clip covering the roll area, so the trail never spills onto the keyboard.</summary>
        private void EnsureRollClip(int rollLeft, int rollWidth, int height)
        {
            if (rollClip != null && rollClipWidth == rollWidth && rollClipHeight == height)
            {
                return;
            }

            if (rollClip != null)
            {
                rollClip.Dispose();
            }

            rollClipWidth = rollWidth;
            rollClipHeight = height;
            rollClip = new Region(new Rectangle(rollLeft, 0, rollWidth, height));
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (!playing || !Visible || useCaptureTime)
            {
                timer.Stop();
                return;
            }
            Invalidate();
        }

        /// <summary>
        /// Current playhead position in seconds. The tune loops while it plays, so the
        /// position wraps at the sequence duration.
        /// </summary>
        private double CurrentSeconds()
        {
            if (useCaptureTime)
            {
                return captureTime;
            }

            double value = elapsedBase;
            if (playing && clock.IsRunning)
            {
                value += clock.Elapsed.TotalSeconds;
            }
            if (sequenceDuration > 0.05)
            {
                value = value % sequenceDuration;
            }
            return value;
        }

        /// <summary>
        /// Turns the parsed sequence into a flat note list. Tempo changes are not tracked
        /// per event: <see cref="MidiTextFormat.Parse"/> already collapses the first tempo
        /// event into <see cref="MidiSequence.MicrosecondsPerQuarter"/>, and using that
        /// single value keeps note times consistent with <see cref="MidiSequence.Duration"/>.
        /// </summary>
        private void Flatten(MidiSequence sequence)
        {
            int ticksPerQuarter = sequence.TicksPerQuarterNote > 0 ? sequence.TicksPerQuarterNote : 480;
            double secondsPerTick = sequence.SecondsPerTick;
            if (secondsPerTick <= 0 || double.IsNaN(secondsPerTick) || double.IsInfinity(secondsPerTick))
            {
                secondsPerTick = 0.5 / ticksPerQuarter;
            }

            sequenceDuration = sequence.Duration;
            beatSeconds = ticksPerQuarter * secondsPerTick;
            if (beatSeconds <= 0.001)
            {
                beatSeconds = 0.5;
            }

            double endOfSequence = sequenceDuration > 0.05 ? sequenceDuration : 0;
            int lowest = 127;
            int highest = 0;
            Dictionary<int, List<PendingNote>> pending = new Dictionary<int, List<PendingNote>>();

            foreach (MidiTrack midiTrack in sequence.Tracks)
            {
                long ticks = 0;
                foreach (MidiEvent midiEvent in midiTrack.Events)
                {
                    ticks += midiEvent.Delta;
                    double time = ticks * secondsPerTick;

                    if (midiEvent.Kind == MidiEventKind.NoteOn && midiEvent.Data2 > 0)
                    {
                        int key = (midiEvent.Channel << 7) | (midiEvent.Data1 & 0x7F);
                        List<PendingNote> stack;
                        if (!pending.TryGetValue(key, out stack))
                        {
                            stack = new List<PendingNote>();
                            pending.Add(key, stack);
                        }

                        PendingNote started = new PendingNote();
                        started.Start = time;
                        started.Velocity = midiEvent.Data2;
                        stack.Add(started);
                        continue;
                    }

                    bool noteOff = midiEvent.Kind == MidiEventKind.NoteOff ||
                                   (midiEvent.Kind == MidiEventKind.NoteOn && midiEvent.Data2 == 0);
                    if (!noteOff)
                    {
                        continue;
                    }

                    int offKey = (midiEvent.Channel << 7) | (midiEvent.Data1 & 0x7F);
                    List<PendingNote> offStack;
                    if (!pending.TryGetValue(offKey, out offStack) || offStack.Count == 0)
                    {
                        continue;
                    }

                    // Overlapping notes of the same pitch are paired last-in-first-out.
                    PendingNote ended = offStack[offStack.Count - 1];
                    offStack.RemoveAt(offStack.Count - 1);
                    AddNote(ended.Start, time, midiEvent.Data1, midiEvent.Channel, ended.Velocity,
                        ref lowest, ref highest);
                }
            }

            // Notes without a matching note-off are clipped at the end of the sequence.
            foreach (KeyValuePair<int, List<PendingNote>> pair in pending)
            {
                int pitch = pair.Key & 0x7F;
                int channel = (pair.Key >> 7) & 0x0F;
                foreach (PendingNote orphan in pair.Value)
                {
                    double end = orphan.Start > endOfSequence ? orphan.Start : endOfSequence;
                    AddNote(orphan.Start, end, pitch, channel, orphan.Velocity, ref lowest, ref highest);
                }
            }

            notes.Sort(delegate(RollNote a, RollNote b) { return a.Start.CompareTo(b.Start); });
            hasNotes = notes.Count > 0;
            if (!hasNotes)
            {
                lowPitch = 36;
                highPitch = 84;
                hintText = "no tune";
                return;
            }

            lowPitch = lowest - PitchMargin;
            highPitch = highest + PitchMargin;
            int span = highPitch - lowPitch;
            if (span < MinPitchSpan)
            {
                int pad = (MinPitchSpan - span) / 2;
                lowPitch -= pad;
                highPitch += pad;
            }
            if (lowPitch < 0)
            {
                lowPitch = 0;
            }
            if (highPitch > 127)
            {
                highPitch = 127;
            }
            if (highPitch <= lowPitch)
            {
                highPitch = lowPitch + 1;
            }

            hintText = "paused";
        }

        private void AddNote(double start, double end, int pitch, int channel, int velocity,
            ref int lowest, ref int highest)
        {
            if (start < 0)
            {
                start = 0;
            }

            double length = end - start;
            if (length < 0.03)
            {
                // Staccato notes would otherwise collapse to nothing on screen.
                length = 0.03;
            }

            RollNote note = new RollNote();
            note.Start = start;
            note.Length = length;
            note.Pitch = pitch;
            note.Channel = channel;
            note.Velocity = velocity;
            notes.Add(note);

            if (pitch < lowest)
            {
                lowest = pitch;
            }
            if (pitch > highest)
            {
                highest = pitch;
            }
        }

        private static bool IsBlackKey(int pitch)
        {
            int note = pitch % 12;
            return note == 1 || note == 3 || note == 6 || note == 8 || note == 10;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Stop();
                timer.Dispose();
                hintFont.Dispose();
                hintFormat.Dispose();
                backgroundBrush.Dispose();
                blackRowBrush.Dispose();
                keyboardBrush.Dispose();
                blackKeyBrush.Dispose();
                hintBrush.Dispose();
                highlightBrush.Dispose();
                for (int i = 0; i < noteBrushes.Length; i++)
                {
                    noteBrushes[i].Dispose();
                    ghostBrushes[i].Dispose();
                }
                rowPen.Dispose();
                gridPen.Dispose();
                barPen.Dispose();
                keyEdgePen.Dispose();
                playheadGlowPen.Dispose();
                playheadPen.Dispose();
                if (trailBrush != null)
                {
                    trailBrush.Dispose();
                    trailBrush = null;
                }
                if (rollClip != null)
                {
                    rollClip.Dispose();
                    rollClip = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
