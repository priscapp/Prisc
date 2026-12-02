using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Prisc.VideoSDK.Model;
using Prisc.VideoSDK.Playback;

namespace Prisc.VideoSDK.Editing
{
    /// <summary>How far a change to the session's project reaches — the player and the window key
    /// their reactions off this, so the classification is part of the editing contract.</summary>
    public enum ProjectChangeKind
    {
        /// <summary>A mid-gesture state (pointer still down): the preview should track it, but
        /// nothing was pushed to undo and nothing was persisted — the gesture's
        /// <see cref="EditGesture.Commit"/> raises the real change once.</summary>
        Preview,

        /// <summary>A committed edit that leaves the set of decoded streams unchanged (move, trim,
        /// split, volume, transform, rename…): the player absorbs it without rebuilding
        /// decoders.</summary>
        Mapping,

        /// <summary>The stream/track set or the timing membership changed (items or tracks added or
        /// removed, sources relinked, undo/redo): the window re-seeks a paused player so the frame
        /// on screen matches the new model.</summary>
        Structural,
    }

    /// <summary>Raised for every observable change to <see cref="EditorSession.Project"/>.
    /// <see cref="Origin"/> is whatever the mutator's caller passed as its <c>origin</c> argument
    /// (null when it passed nothing) — a consumer that both writes and listens (the inspector)
    /// compares it against itself to skip re-reading its own edits.</summary>
    public sealed class ProjectChangedEventArgs : EventArgs
    {
        public ProjectChangedEventArgs(ProjectChangeKind kind, object origin)
        {
            Kind = kind;
            Origin = origin;
        }

        public ProjectChangeKind Kind { get; }

        public object Origin { get; }
    }

    /// <summary>A voice take in progress, as the timeline draws it: the audio row it will land
    /// on, where it starts, and the project span its recording covers so far: a ghost clip, not
    /// a model item (see <see cref="EditorSession.BeginVoiceTake"/>).</summary>
    public sealed record VoiceTakeGhost(Guid TrackId, long StartTicks, long DurationTicks)
    {
        /// <summary>Exclusive end of the ghost on the project timeline.</summary>
        public long EndTicks => StartTicks + DurationTicks;
    }

    /// <summary>Raised when a mutation produced a project that fails <see cref="Project.Validate"/>
    /// and was rolled back. Surfaced as an event rather than an exception because the mutators are
    /// driven from pointer/keyboard handlers where a throw would tear the interaction down — the
    /// project is already back in its pre-mutation state when this fires.</summary>
    public sealed class ValidationFailureEventArgs : EventArgs
    {
        public ValidationFailureEventArgs(string operation, IReadOnlyList<string> errors)
        {
            Operation = operation;
            Errors = errors;
        }

        /// <summary>The undo label of the operation that was rolled back.</summary>
        public string Operation { get; }

        public IReadOnlyList<string> Errors { get; }
    }

    /// <summary>Where the session writes the project file. <see cref="Write"/> is called on the
    /// session's thread with the complete serialized project; implementations own any queueing or
    /// background I/O (the UI's latest-wins autosave writer implements this).</summary>
    public interface IEditorPersistence
    {
        void Write(byte[] utf8Json);
    }

    /// <summary>
    /// One pointer drag (or any other multi-step interaction) as a single undoable unit, returned
    /// by <see cref="EditorSession.BeginGesture"/>. While the gesture is open, session mutations
    /// raise <see cref="ProjectChangeKind.Preview"/> only — no undo entries, no persistence.
    /// <see cref="Commit"/> pushes exactly one undo entry spanning the whole gesture (none when it
    /// ended where it started); <see cref="Cancel"/> — or disposal without a commit, the Esc path —
    /// restores the state the gesture began from.
    /// </summary>
    public sealed class EditGesture : IDisposable
    {
        private readonly EditorSession _session;
        private bool _finished;

        internal EditGesture(EditorSession session, string label, object origin,
            string beforeJson, Guid[] beforeSelection)
        {
            _session = session;
            Label = label;
            Origin = origin;
            BeforeJson = beforeJson;
            BeforeSelection = beforeSelection;
        }

        public string Label { get; }

        internal object Origin { get; }

        internal string BeforeJson { get; }

        internal Guid[] BeforeSelection { get; }

        /// <summary>The strongest kind any inner mutation carried — what <see cref="Commit"/>
        /// raises, so a gesture containing a delete still announces itself as structural.</summary>
        internal ProjectChangeKind Kind { get; set; } = ProjectChangeKind.Mapping;

        /// <summary>The exempt clips' real-time extents as the gesture began, or null when there
        /// were none: every step of a drag re-fits from these rather than from the previous step,
        /// so a step's rounding or end-trim does not outlast it. A speed-item drag re-fits every
        /// exempt clip (see <see cref="EditorSession.RefitExemptItems"/>), and a clip's own drag
        /// re-fits that clip (see <see cref="EditorSession.MoveItems"/>).</summary>
        internal EditorSession.ExemptSnapshot ExemptBefore { get; set; }

        /// <summary>True once a step of this gesture re-fit the exempt clips: the flag that
        /// lets a drag which comes back to its starting mapping put their original durations
        /// back instead of leaving a re-fit in place.</summary>
        internal bool ExemptRefitApplied { get; set; }

        /// <summary>Each clip the gesture trimmed, with the span it began with: what
        /// <see cref="EditorSession.CommitGesture"/> measures the growth against.</summary>
        internal Dictionary<Guid, (long Start, long End)> TrimmedSpans { get; } = new Dictionary<Guid, (long, long)>();

        /// <summary>Ends the gesture, pushing one undo entry and persisting — unless nothing
        /// actually changed, in which case a no-op drag costs nothing.</summary>
        public void Commit()
        {
            Finish();
            _session.CommitGesture(this);
        }

        /// <summary>Ends the gesture, restoring the project (and selection) to the state it began
        /// from. Nothing is pushed to undo and nothing is persisted.</summary>
        public void Cancel()
        {
            Finish();
            _session.CancelGesture(this);
        }

        /// <summary>Disposal without a prior <see cref="Commit"/> cancels — <c>using</c> a gesture
        /// makes an exception mid-drag restore the project instead of stranding it.</summary>
        public void Dispose()
        {
            if (!_finished)
                Cancel();
        }

        private void Finish()
        {
            if (_finished)
                throw new InvalidOperationException("The gesture has already ended.");
            _finished = true;
        }
    }

    /// <summary>
    /// The editing session: owns the live <see cref="Project"/> and is the single mutation funnel
    /// for the timeline, inspector, gizmo and toolbar. Every mutator runs the same pipeline —
    /// snapshot, mutate, <see cref="Project.Normalize"/>, <see cref="Project.Validate"/> (a failure
    /// rolls the project back and raises <see cref="ValidationFailed"/> instead of throwing), undo
    /// push, persistence, <see cref="ProjectChanged"/> — so no entry point can leave the model
    /// half-updated or unrecorded.
    ///
    /// Undo is whole-project JSON snapshots (the project is a few KB and round-trips all ids, so a
    /// restore still hits the player's cheap update path); <see cref="Undo"/>/<see cref="Redo"/>
    /// <b>replace</b> the <see cref="Project"/> instance. Selection lives here too, so the
    /// timeline, inspector and gizmo cannot disagree about it.
    ///
    /// Not thread-safe: call everything on the owning (UI) thread. The injected
    /// <c>saveScheduler</c> is how the host debounces persistence — the session hands it a callback
    /// which, whenever the host runs it, writes the <b>latest</b> state through the
    /// <see cref="IEditorPersistence"/>.
    /// </summary>
    public sealed class EditorSession
    {
        /// <summary>Undo depth cap. Snapshots are a few KB each, so 100 entries stay well under
        /// the memory budget while covering any plausible editing run.</summary>
        public const int UndoCapacity = 100;

        /// <summary>Consecutive edits sharing a coalesce key merge into one undo entry when they
        /// arrive within this window of each other (spinner mashing is one undo).</summary>
        public const long CoalesceWindowMs = 1000;

        private readonly IEditorPersistence _persist;
        private readonly Action<Action> _saveScheduler;
        /// <summary>Who this session is to the process-wide clipboard: a paste restores the rows a
        /// cut took away only into the session that made the cut (<see cref="PasteClipboard"/>).</summary>
        private readonly Guid _clipboardIdentity = Guid.NewGuid();
        private readonly List<UndoEntry> _undo = new List<UndoEntry>();
        private readonly List<UndoEntry> _redo = new List<UndoEntry>();
        private readonly HashSet<Guid> _selectedIds = new HashSet<Guid>();
        private EditGesture _gesture;
        private bool _suppressCoalesce;
        private string _pendingSaveJson;
        private TimeWarp _warpCache;
        private int _warpCacheStamp = -1;
        private int _changeStamp;
        private VoiceTake _voiceTake;
        private Guid? _lastVoiceTrackId;

        /// <summary>Test seam for the coalesce window; production time is
        /// <see cref="Environment.TickCount64"/>.</summary>
        internal Func<long> Clock = () => Environment.TickCount64;

        /// <param name="project">The project to edit. Normalized here so the session's very first
        /// undo snapshot is already in canonical form.</param>
        /// <param name="persist">Where committed states are written, or null for an unpersisted
        /// session (tests, throwaway previews).</param>
        /// <param name="saveScheduler">Debounce seam: called with a save callback after every
        /// committed change; run the callback to write the latest state. Null runs saves
        /// immediately.</param>
        public EditorSession(Project project, IEditorPersistence persist, Action<Action> saveScheduler)
        {
            ArgumentNullException.ThrowIfNull(project);

            project.Normalize();
            // a group with one row left in it has nothing to keep in step (see
            // TimelineOps.CollapseLoneGroups): a recording that only ever had a screen row, or a
            // saved edit from before lone groups were dissolved, opens already collapsed.
            TimelineOps.CollapseLoneGroups(project);
            Project = project;
            _persist = persist;
            _saveScheduler = saveScheduler ?? (save => save());
        }

        /// <summary>The live model. The instance is <b>replaced</b> by <see cref="Undo"/>/<see cref="Redo"/>
        /// — hold on to ids, not object references, across changes.</summary>
        public Project Project { get; private set; }

        /// <summary>The timeline's current length in 100ns ticks (see
        /// <see cref="Model.Project.GetDurationTicks"/>).</summary>
        public long DurationTicks => Project.GetDurationTicks();

        /// <summary>The project's speed warp (<see cref="TimeWarp.Build"/> of the live model),
        /// rebuilt lazily after every observable change and cached in between: the
        /// project-time to output-time mapping a host needs to turn a wall-clock elapsed into
        /// project ticks (the voice recorder) or to label the ruler. Never null; an unwarped
        /// project gets an identity warp.</summary>
        public TimeWarp CurrentWarp
        {
            get
            {
                if (_warpCache == null || _warpCacheStamp != _changeStamp)
                {
                    _warpCache = TimeWarp.Build(Project);
                    _warpCacheStamp = _changeStamp;
                }
                return _warpCache;
            }
        }

        public event EventHandler<ProjectChangedEventArgs> ProjectChanged;

        public event EventHandler SelectionChanged;

        /// <summary>Raised whenever <see cref="CanUndo"/>/<see cref="CanRedo"/> may have changed.</summary>
        public event EventHandler HistoryChanged;

        /// <summary>See <see cref="ValidationFailureEventArgs"/> — the failed mutation was already
        /// rolled back when this fires.</summary>
        public event EventHandler<ValidationFailureEventArgs> ValidationFailed;

        /// <summary>Raised with a sentence for the user when an edit did something they could not
        /// otherwise tell, such as refusing part of what was asked. The host shows it for a few
        /// seconds.</summary>
        public event EventHandler<string> StatusRaised;

        /// <summary>Deep clone via a JSON round-trip — what the window hands
        /// <c>CompositionPlayer.UpdateProject</c>, which retains the reference and reads it from
        /// background rebuild threads, so it must never see the live mutable instance.</summary>
        public Project SnapshotForPlayer() => Project.FromJson(Project.ToJson());

        // ------------------------------------------------------------------------------ selection

        /// <summary>The selected item ids, in no particular order. Empty when nothing is
        /// selected.</summary>
        public IReadOnlyList<Guid> SelectedItemIds => SelectionSnapshot();

        /// <summary>The rows holding selected clips, lowest order first. What the group commands act
        /// on: there is no selection of rows, only of the clips on them.</summary>
        public IReadOnlyList<Guid> SelectedTrackIds
        {
            get
            {
                var rows = Project.Items.Where(i => _selectedIds.Contains(i.Id)).Select(i => i.TrackId).ToHashSet();
                return Project.Tracks.Where(t => rows.Contains(t.Id)).Select(t => t.Id).ToList();
            }
        }

        public bool IsSelected(Guid itemId) => _selectedIds.Contains(itemId);

        /// <summary>The selected item when exactly one is selected, resolved against the live
        /// <see cref="Project"/> on every read (items are replaced by undo/redo, so a cached
        /// reference would go stale). Null with nothing selected, with several selected, or when the
        /// selected item no longer exists, so an edit that takes one clip cannot silently reach an
        /// arbitrary member of a multi-selection.</summary>
        public Item SoleSelectedItem =>
            _selectedIds.Count == 1 ? Project.Items.FirstOrDefault(i => _selectedIds.Contains(i.Id)) : null;

        /// <summary>Makes the item the whole selection (null clears).</summary>
        public void Select(Guid? itemId)
        {
            if (itemId == null)
            {
                ClearSelection();
                return;
            }

            var id = itemId.Value;
            if (_selectedIds.Count == 1 && _selectedIds.Contains(id))
                return;

            _selectedIds.Clear();
            _selectedIds.Add(id);
            RaiseSelectionEdited();
        }

        /// <summary>Adds the item to the selection, or takes it out if it is already there.</summary>
        public void ToggleSelected(Guid itemId)
        {
            if (!_selectedIds.Remove(itemId))
                _selectedIds.Add(itemId);
            RaiseSelectionEdited();
        }

        /// <summary>Makes these items the selection, ignoring ids not in the project.</summary>
        public void SelectMany(IEnumerable<Guid> itemIds)
        {
            var live = itemIds.ToHashSet();
            live.IntersectWith(Project.Items.Select(i => i.Id));
            if (_selectedIds.SetEquals(live))
                return;

            _selectedIds.Clear();
            _selectedIds.UnionWith(live);
            RaiseSelectionEdited();
        }

        public void ClearSelection()
        {
            if (_selectedIds.Count == 0)
                return;

            _selectedIds.Clear();
            RaiseSelectionEdited();
        }

        /// <summary>A selection change ends any coalescing run: even a caller whose coalesce key
        /// forgot to name its item cannot merge edits made to two different selections into one
        /// entry.</summary>
        private void RaiseSelectionEdited()
        {
            _suppressCoalesce = true;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Whether a drag of the selection would bring clips that are not selected.</summary>
        public bool HasLinkedClips => TimelineOps.TimeLinked(Project, _selectedIds).Count > _selectedIds.Count;

        /// <summary>Extends the selection to everything a drag of it would bring, which is the
        /// explicit way to copy or delete that set: those commands act on the exact selection.</summary>
        public void SelectLinkedClips() => SelectMany(TimelineOps.TimeLinked(Project, _selectedIds));

        // ------------------------------------------------------------------------------- gestures

        /// <summary>True while a gesture is open. Hosts gate history commands on this —
        /// <see cref="Undo"/>/<see cref="Redo"/> during a drag would throw.</summary>
        public bool IsGestureActive => _gesture != null;

        /// <summary>Opens a gesture (see <see cref="EditGesture"/>). Gestures do not nest — a
        /// second call before the first gesture ended is a programming error and throws.</summary>
        public EditGesture BeginGesture(string label, object origin = null)
        {
            if (_gesture != null)
                throw new InvalidOperationException($"Gesture '{_gesture.Label}' is still in progress.");

            _gesture = new EditGesture(this, label, origin, Project.ToJson(), SelectionSnapshot())
            {
                ExemptBefore = CaptureExemptSpans(Project),
            };
            return _gesture;
        }

        internal void CommitGesture(EditGesture gesture)
        {
            _gesture = null;

            foreach (var (itemId, span) in gesture.TrimmedSpans)
            {
                if (Project.Items.FirstOrDefault(i => i.Id == itemId) is { } item)
                    TimelineOps.RebaseGrownSpan(Project, item, span.Start, span.End);
            }

            var after = Project.ToJson();
            if (after != gesture.BeforeJson)
            {
                PushUndo(new UndoEntry
                {
                    Label = gesture.Label,
                    BeforeJson = gesture.BeforeJson,
                    BeforeSelection = gesture.BeforeSelection,
                    TimestampMs = Clock(),
                });
                SchedulePersist(after);
                RaiseProjectChanged(gesture.Kind, gesture.Origin);
            }

            DiscardPendingVoiceTrack();
        }

        internal void CancelGesture(EditGesture gesture)
        {
            _gesture = null;

            if (Project.ToJson() != gesture.BeforeJson)
            {
                RestoreInPlace(gesture.BeforeJson);
                SelectMany(gesture.BeforeSelection);
                RaiseProjectChanged(gesture.Kind, gesture.Origin);
            }

            DiscardPendingVoiceTrack();
        }

        // ------------------------------------------------------------------------------ output box

        /// <summary>The largest and smallest output dimension a canvas may take. The lower bound is
        /// two rather than one because the encoder only accepts even sizes (yuv420p).</summary>
        public const int MinOutputDimension = 2;

        public const int MaxOutputDimension = 16384;

        /// <summary>
        /// Resizes the output canvas, in one undo entry. Items are placed as fractions of the
        /// canvas, so this rescales the whole composition rather than cropping it — an aspect change
        /// therefore re-letterboxes the material inside the new frame.
        ///
        /// The size is clamped and rounded to even (<see cref="ClampOutputDimension"/>) before it is
        /// applied, so a hand-typed odd size cannot reach the encoder. False means nothing changed
        /// (the clamped size is the one already set) or validation rolled the change back.
        /// </summary>
        public bool SetOutputSize(int widthPx, int heightPx, object origin = null) =>
            Mutate("Resize Canvas", ProjectChangeKind.Structural, null, origin, p =>
            {
                var w = ClampOutputDimension(widthPx);
                var h = ClampOutputDimension(heightPx);
                if (p.Output.WidthPx == w && p.Output.HeightPx == h)
                    return false;

                p.Output.WidthPx = w;
                p.Output.HeightPx = h;
                return true;
            }, failureValue: false);

        /// <summary>Brings one canvas dimension into range and onto an even number (yuv420p), which
        /// is what <see cref="SetOutputSize"/> stores and what the resolution picker offers.</summary>
        public static int ClampOutputDimension(int value)
        {
            var clamped = Math.Clamp(value, MinOutputDimension, MaxOutputDimension);
            return clamped - (clamped % 2);
        }

        /// <summary>
        /// Sets the output frame rate, in one undo entry. Output is CFR, so this is the grid every
        /// composed frame lands on when the edit is rendered; the preview composes on demand and is
        /// unaffected, which is why this is a mapping rather than a structural change. The rate is a
        /// rational so 29.97 (30000/1001) survives exactly.
        ///
        /// False means the rational was not positive, nothing changed (that rate is already set), or
        /// validation rolled the change back.
        /// </summary>
        public bool SetOutputFrameRate(int fpsNum, int fpsDen, object origin = null)
        {
            if (fpsNum <= 0 || fpsDen <= 0)
                return false;

            return Mutate("Change Frame Rate", ProjectChangeKind.Mapping, null, origin, p =>
            {
                if (p.Output.FpsNum == fpsNum && p.Output.FpsDen == fpsDen)
                    return false;

                p.Output.FpsNum = fpsNum;
                p.Output.FpsDen = fpsDen;
                return true;
            }, failureValue: false);
        }

        /// <summary>
        /// The natural frame rate of the material: the first video stream that declares one, among
        /// the sources the timeline actually plays — the recording that started the session, or the
        /// first video imported into an edit built from scratch. Deliberately <i>first</i> rather
        /// than largest (<see cref="GetNativeSize"/>'s rule): a 30fps recording carrying a 60fps
        /// webcam on track 2 is still a 30fps edit. Null when nothing referenced declares a rate,
        /// which is why the picker's native entry is optional.
        /// </summary>
        public static (int Num, int Den)? GetNativeFrameRate(Project project)
        {
            if (project?.Sources == null)
                return null;

            foreach (var source in project.Sources)
            {
                if (source.Streams == null || !IsSourceReferenced(project, source.Id))
                    continue;

                foreach (var stream in source.Streams)
                {
                    if (stream.Kind != StreamKind.Video ||
                        stream.AvgFrameRateNum <= 0 || stream.AvgFrameRateDen <= 0)
                        continue;

                    return (stream.AvgFrameRateNum, stream.AvgFrameRateDen);
                }
            }

            return null;
        }

        /// <summary>
        /// The highest frame rate among the video streams the timeline actually plays: the most a
        /// render can usefully be encoded at, since frames above it would only repeat pictures that
        /// already exist. Unlike <see cref="GetNativeFrameRate"/> this is the <i>largest</i> rate,
        /// so a 60fps webcam on a 30fps recording lets the render keep the webcam's motion. Null
        /// when nothing referenced declares a rate (an edit of text and stills).
        /// </summary>
        public static (int Num, int Den)? GetMaxFrameRate(Project project)
        {
            if (project?.Sources == null)
                return null;

            (int Num, int Den)? best = null;
            foreach (var source in project.Sources)
            {
                if (source.Streams == null || !IsSourceReferenced(project, source.Id))
                    continue;

                foreach (var stream in source.Streams)
                {
                    if (stream.Kind != StreamKind.Video ||
                        stream.AvgFrameRateNum <= 0 || stream.AvgFrameRateDen <= 0)
                        continue;

                    // cross-multiplied, so 30000/1001 and 30/1 compare exactly
                    if (best == null || (long)stream.AvgFrameRateNum * best.Value.Den > (long)best.Value.Num * stream.AvgFrameRateDen)
                        best = (stream.AvgFrameRateNum, stream.AvgFrameRateDen);
                }
            }

            return best;
        }

        /// <summary>
        /// The natural size of the material: the largest video stream among the sources the timeline
        /// actually plays — for a screen recording, the recording itself, and for an edit whose
        /// second track is a webcam, still the recording. Null when nothing video is referenced (an
        /// edit built only from text, audio, or nothing at all), which is why the picker's native
        /// entry is optional.
        /// </summary>
        public static (int WidthPx, int HeightPx)? GetNativeSize(Project project)
        {
            if (project?.Sources == null)
                return null;

            (int W, int H)? best = null;
            foreach (var source in project.Sources)
            {
                if (source.Streams == null || !IsSourceReferenced(project, source.Id))
                    continue;

                foreach (var stream in source.Streams)
                {
                    if (stream.Kind != StreamKind.Video || stream.Width <= 0 || stream.Height <= 0)
                        continue;

                    // the displayed size, not the stored one: a non-square-pixel stream's native
                    // canvas is the shape it is meant to be seen at
                    var w = (int)Math.Round(stream.DisplayWidth);
                    var h = (int)Math.Round(stream.DisplayHeight);
                    if (best == null || (long)w * h > (long)best.Value.W * best.Value.H)
                        best = (w, h);
                }
            }

            return best;
        }

        // --------------------------------------------------------------------------- timeline ops

        /// <summary>Wraps <see cref="TimelineOps.Move"/>: exactly these clips, clamped at the origin.
        /// A drag freezes the set from <see cref="TimelineOps.TimeLinked"/> at press and passes it
        /// on every step, so a clip it passes over does not join. Returns the delta actually applied
        /// — 0 when clamped away entirely or when the result was rolled back (a move onto an
        /// occupied span of the same track), and the whole set stops then. Inside a gesture an
        /// exempt clip keeps the real-time span the gesture began with, so an end-trim at a
        /// neighbour lasts only while the clip is up against it.</summary>
        public long MoveItems(IEnumerable<Guid> itemIds, long deltaTicks, object origin = null) =>
            Mutate("Move", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.Move(p, itemIds, deltaTicks, _gesture?.ExemptBefore is { } start ? start.OutputSpanOf : null));

        /// <summary>Wraps <see cref="TimelineOps.TrimStart"/>: this clip's edge alone, on every kind of
        /// row. A trim that grows the clip hands grouped overlays under the new span its clock, once
        /// on release for a drag (see <see cref="TrimItem"/>). Returns the delta actually applied.</summary>
        public long TrimItemStart(Guid itemId, long deltaTicks, object origin = null) =>
            TrimItem(itemId, origin, p => TimelineOps.TrimStart(p, itemId, deltaTicks));

        /// <summary>Wraps <see cref="TimelineOps.TrimEnd"/>: this clip's edge alone, as
        /// <see cref="TrimItemStart"/> does. Returns the delta actually applied.</summary>
        public long TrimItemEnd(Guid itemId, long deltaTicks, object origin = null) =>
            TrimItem(itemId, origin, p => TimelineOps.TrimEnd(p, itemId, deltaTicks));

        /// <summary>One step of a trim, ending with <see cref="TimelineOps.RebaseGrownSpan"/>. A drag
        /// waits for its release (<see cref="CommitGesture"/>), and measures from the span the clip
        /// began with: a pointer step at a time would cut an overlay once per step, and a drag out
        /// and back would leave those cuts behind.</summary>
        private long TrimItem(Guid itemId, object origin, Func<Project, long> trim) =>
            Mutate("Trim", ProjectChangeKind.Mapping, null, origin, p =>
            {
                var item = RequireItem(p, itemId);
                var (start, end) = (item.TimelineStartTicks, item.TimelineEndTicks);
                var applied = trim(p);
                if (_gesture != null)
                    _gesture.TrimmedSpans.TryAdd(itemId, (start, end));
                else
                    TimelineOps.RebaseGrownSpan(p, item, start, end);
                return applied;
            });

        /// <summary>Wraps <see cref="TimelineOps.SetSpeed"/> (single clip, re-timed in place, with the
        /// overlays a screen clip keeps in step). Returns the speed actually stored.</summary>
        public double SetItemSpeed(Guid itemId, double speed, object origin = null) =>
            Mutate("Speed", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.SetSpeed(p, itemId, speed), failureValue: 1.0);

        /// <summary>Sets a speed effect item's target factor (<see cref="SpeedContent.Factor"/>),
        /// clamped to its valid range — the item's span is untouched, unlike
        /// <see cref="SetItemSpeed"/>'s re-timing. Coalesced per item so spinner mashing is one
        /// undo. Returns the factor actually stored (1.0 for non-speed content).</summary>
        public double SetSpeedFactor(Guid itemId, double factor, object origin = null) =>
            Mutate("Speed Target", ProjectChangeKind.Mapping, $"speed-factor:{itemId}", origin, p =>
            {
                var item = RequireItem(p, itemId);
                if (item.Content is not SpeedContent speed)
                    return 1.0;

                factor = Math.Clamp(factor, 0.1, 10);
                speed.Factor = factor;
                return factor;
            }, failureValue: 1.0);

        /// <summary>Sets a speed item's pitch-correction flag: whether the audio under it is
        /// time-stretched (pitch stays put) or plainly resampled (pitch rides with the speed).
        /// A mapping change — no output instant moves.</summary>
        public void SetSpeedPitchCorrect(Guid itemId, bool pitchCorrect, object origin = null) =>
            Mutate(pitchCorrect ? "Enable Pitch Correction" : "Disable Pitch Correction",
                ProjectChangeKind.Mapping, null, origin, p =>
            {
                var item = RequireItem(p, itemId);
                if (item.Content is SpeedContent speed)
                    speed.PitchCorrect = pitchCorrect;
            });

        /// <summary>
        /// Sets a media clip's <see cref="MediaContent.SpeedWarpExempt"/> flag and re-fits its
        /// project span so the same source keeps playing over the same real time. Flipping the
        /// flag on turns the clip's project span into its output span (it played that many
        /// project ticks; from now on it plays that many output ticks, wherever the warp puts
        /// them); flipping it off does the reverse. Under an identity warp nothing but the flag
        /// changes. The re-fit is clamped like a speed change is (<see cref="TimelineOps.SetSpeed"/>):
        /// never under <see cref="TimelineOps.MinSegmentTicks"/>, never into the next clip on
        /// the row. A mapping change: the flag decides which clock the mixer runs the clip on,
        /// not which streams are decoded. No-op for non-media items.
        /// </summary>
        public void SetSpeedWarpExempt(Guid itemId, bool value, object origin = null) =>
            Mutate(value ? "Exempt from Speed Warp" : "Follow Speed Warp", ProjectChangeKind.Mapping,
                null, origin, p =>
            {
                var item = RequireItem(p, itemId);
                if (item.Content is not MediaContent media || media.SpeedWarpExempt == value)
                    return;

                var warp = TimeWarp.Build(p);
                media.SpeedWarpExempt = value;
                if (warp.IsIdentity)
                    return;

                if (value)
                {
                    // the project span it covered is the real time it played for
                    TimelineOps.FitExemptItem(p, warp, item, item.DurationTicks);
                }
                else
                {
                    var outputSpan = warp.OutputSpan(item.TimelineStartTicks, item.TimelineEndTicks);
                    item.DurationTicks = TimelineOps.ClampDurationToRow(p, item, outputSpan);
                }
            });

        /// <summary>Wraps <see cref="TimelineOps.SplitItem"/>: cuts this clip and nothing else, not
        /// even the rest of its recording. The timeline's right-click split.</summary>
        public bool SplitItemAt(Guid itemId, long timelineTicks, object origin = null) =>
            Mutate("Split", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.SplitItem(p, itemId, timelineTicks));

        /// <summary>The split-everything command: wraps <see cref="TimelineOps.SplitAcross"/>, which
        /// cuts every item running through the playhead — video, audio, text and image rows alike — all or
        /// nothing per group. Deliberately ignores the selection: this is the "cut straight down the
        /// timeline" gesture, and a selected clip must not quietly narrow it to one row (the
        /// right-click menu is what cuts a single clip). A refused group raises
        /// <see cref="StatusRaised"/>, whether or not other groups were cut. Returns true when
        /// anything split.</summary>
        public bool SplitAtPlayhead(long playheadTicks, object origin = null)
        {
            var refused = false;
            var cut = Mutate("Split", ProjectChangeKind.Mapping, null, origin, p =>
            {
                var result = TimelineOps.SplitAcross(p, playheadTicks);
                refused = result.Refused;
                return result.Cut;
            });

            if (refused)
                StatusRaised?.Invoke(this, "Couldn't cut one group: a clip edge is too close to the playhead.");
            return cut;
        }

        /// <summary>Wraps <see cref="TimelineOps.RippleDelete"/> (the clip's span cut out of its
        /// group's rows, gap closes on all tracks), then prunes every row that lost its last item
        /// (<see cref="PruneEmptiedTracks"/>) — inside the same mutation, so one undo restores
        /// tracks and items together.</summary>
        public void RippleDeleteItem(Guid itemId, object origin = null) =>
            Mutate("Delete", ProjectChangeKind.Structural, null, origin, p => RippleDeleteAndPrune(p, itemId));

        /// <summary>Whether <see cref="RippleDeleteItem"/> would go through — tried on a copy,
        /// because the shift can run a clip on a row outside the group into a neighbour that
        /// straddles the cut, and only validation knows.</summary>
        public bool CanRippleDeleteItem(Guid itemId) => DryRun(p =>
        {
            RippleDeleteAndPrune(p, itemId);
            return true;
        });

        private static void RippleDeleteAndPrune(Project project, Guid itemId)
        {
            var held = RowsHoldingClips(project);
            TimelineOps.RippleDelete(project, itemId);
            PruneEmptiedTracks(project, held);
        }

        /// <summary>Wraps <see cref="TimelineOps.Delete"/> over exactly these clips (no ripple), with
        /// the same track prune as <see cref="RippleDeleteItem"/>, in one undo entry.</summary>
        public void DeleteItems(IEnumerable<Guid> itemIds, object origin = null) =>
            Mutate("Delete", ProjectChangeKind.Structural, null, origin, p => DeleteAndPrune(p, itemIds));

        /// <summary>The body <see cref="DeleteItems"/> and <see cref="CutItems"/> share, so a row
        /// either one empties goes the same way.</summary>
        private static void DeleteAndPrune(Project project, IEnumerable<Guid> itemIds)
        {
            var held = RowsHoldingClips(project);
            foreach (var id in itemIds)
                TimelineOps.Delete(project, id);
            PruneEmptiedTracks(project, held);
        }

        // ---------------------------------------------------------------------------------- gaps

        /// <summary>Wraps <see cref="TimelineOps.FindGap"/> on the live project.</summary>
        public TimelineGap? FindGap(Guid trackId, long ticks) => TimelineOps.FindGap(Project, trackId, ticks);

        /// <summary>Whether <see cref="CloseGap"/> would go through — tried on a copy, so it can
        /// never disagree with the edit. False when a clip on another row of the group sits in the
        /// gap.</summary>
        public bool CanCloseGap(TimelineGap gap) => DryRun(p => TimelineOps.CloseGap(p, gap));

        /// <summary>Wraps <see cref="TimelineOps.CloseGap"/>: everything past the gap on the row and
        /// its group slides left onto the gap's start. Returns false when it was refused.</summary>
        public bool CloseGap(TimelineGap gap, object origin = null) =>
            Mutate("Close Gap", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.CloseGap(p, gap), failureValue: false);

        /// <summary>Wraps <see cref="TimelineOps.RippleCloseGap"/> (the gap's span cut from every
        /// row, everything after it shifted left), with the track prune a cut that empties a row
        /// needs — in the same mutation, so one undo restores both.</summary>
        public bool RippleCloseGap(TimelineGap gap, object origin = null) =>
            Mutate("Ripple Close Gap", ProjectChangeKind.Structural, null, origin, p =>
            {
                var held = RowsHoldingClips(p);
                if (!TimelineOps.RippleCloseGap(p, gap))
                    return false;
                PruneEmptiedTracks(p, held);
                return true;
            }, failureValue: false);

        /// <summary>Wraps <see cref="TimelineOps.FillGapWithFreeze"/>. Returns the new freeze
        /// frame's id, or null when it could not be made.</summary>
        public Guid? FillGapWithFreeze(TimelineGap gap, bool fromLeft, object origin = null) =>
            Mutate("Freeze Frame", ProjectChangeKind.Structural, null, origin,
                p => TimelineOps.FillGapWithFreeze(p, gap, fromLeft), failureValue: null);

        /// <summary>Wraps <see cref="TimelineOps.RejoinGap"/>: the cut between the gap's
        /// neighbors healed on their row, the rest of the row shifted to suit.</summary>
        public bool RejoinGap(TimelineGap gap, object origin = null) =>
            Mutate("Rejoin Clips", ProjectChangeKind.Structural, null, origin,
                p => TimelineOps.RejoinGap(p, gap), failureValue: false);

        /// <summary>Wraps <see cref="TimelineOps.ExtendIntoGap"/> (all-or-nothing).</summary>
        public bool ExtendIntoGap(TimelineGap gap, bool fromLeft, object origin = null) =>
            Mutate("Extend Clip", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.ExtendIntoGap(p, gap, fromLeft), failureValue: false);

        // ------------------------------------------------------------------------- copy and paste

        /// <summary>
        /// What was copied, process-wide so that clips copied in one editor window paste into
        /// another: the <see cref="TimelineOps.Lift"/> of the clips, which holds everything a paste
        /// into a project that has never seen their sources needs. Stored as JSON so every paste
        /// deserializes a private copy.
        /// </summary>
        private static string s_clipboard;

        /// <summary>The <see cref="_clipboardIdentity"/> of the session that filled
        /// <see cref="s_clipboard"/>.</summary>
        private static Guid s_clipboardOwner;

        /// <summary>Copies exactly these clips (a drag's time-linked clips are not brought along).
        /// Returns false, leaving the clipboard alone, when none of them is in the project.</summary>
        public bool CopyItems(IEnumerable<Guid> itemIds)
        {
            var clip = TimelineOps.Lift(Project, itemIds);
            if (clip.Items.Count == 0)
                return false;

            s_clipboard = clip.ToJson();
            s_clipboardOwner = _clipboardIdentity;
            return true;
        }

        /// <summary>Copies exactly these clips and deletes them in one undo entry, emptied rows going
        /// exactly as <see cref="DeleteItems"/> takes them (<see cref="PruneEmptiedTracks"/>). A paste
        /// in this session puts such a row back as it was (<see cref="PasteClipboard"/>).
        /// Returns false, changing nothing, when <see cref="CanCut"/> is false or none of them is in
        /// the project.</summary>
        public bool CutItems(IEnumerable<Guid> itemIds, object origin = null)
        {
            var ids = itemIds.ToList();
            if (!CanCut || !CopyItems(ids))
                return false;

            return Mutate("Cut", ProjectChangeKind.Structural, null, origin, p => DeleteAndPrune(p, ids));
        }

        /// <summary>Whether a Cut can run now: neither a drag nor a voice take owns the model.</summary>
        public bool CanCut => !IsGestureActive && !IsVoiceTakeActive;

        /// <summary>Whether a paste can run now: something was copied, and neither a drag nor a voice
        /// take owns the model. A paste inside a gesture would be thrown away with the drag, and one
        /// during a take could land on the row its ghost is on.</summary>
        public bool CanPaste => s_clipboard != null && CanCut;

        /// <summary>How much was copied, for a menu to describe it. Zeros with nothing copied.</summary>
        public (int Clips, int Rows) ClipboardSize
        {
            get
            {
                if (s_clipboard == null)
                    return (0, 0);

                var clip = Project.FromJson(s_clipboard);
                return (clip.Items.Count, clip.Tracks.Count);
            }
        }

        /// <summary>Pastes the clipboard so its earliest clip starts at
        /// <paramref name="anchor"/>, without fitting it to anything (see
        /// <see cref="TimelineOps.Paste"/>). Returns the pasted clips, which become the selection.
        /// Empty when nothing was pasted.</summary>
        public IReadOnlyList<Guid> PasteAt(long anchor, object origin = null) => PasteClipboard(anchor, null, origin);

        /// <summary>Whether the gap menu's Paste can run: a clip with one row has to fit the gap, and
        /// one with several goes to its own rows wherever the gap's row is.</summary>
        public bool CanPasteIntoGap(TimelineGap gap)
        {
            if (!CanPaste)
                return false;

            var clip = Project.FromJson(s_clipboard);
            return clip.Tracks.Count > 1 || TimelineOps.CanFitInGap(Project, clip, gap);
        }

        /// <summary>The gap menu's Paste, aimed at the gap's start (see the overload).</summary>
        public IReadOnlyList<Guid> PasteIntoGap(TimelineGap gap, object origin = null) =>
            PasteIntoGap(gap, gap.StartTicks, origin);

        /// <summary>The gap menu's Paste at Cursor, aimed at <paramref name="at"/>. A clipboard with
        /// one row is fitted to the gap: it starts as close to <paramref name="at"/> as it can while
        /// still fitting (<see cref="TimelineOps.GapPasteAnchor"/>), and one longer than the gap
        /// starts at its start and is trimmed. A clipboard with several rows starts at
        /// <paramref name="at"/>, as <see cref="PasteAt"/> does.</summary>
        public IReadOnlyList<Guid> PasteIntoGap(TimelineGap gap, long at, object origin = null)
        {
            if (!CanPasteIntoGap(gap))
                return Array.Empty<Guid>();

            var clip = Project.FromJson(s_clipboard);
            var anchor = clip.Tracks.Count == 1 ? TimelineOps.GapPasteAnchor(clip, gap, at) : at;
            return PasteClipboard(anchor, gap, origin);
        }

        private IReadOnlyList<Guid> PasteClipboard(long anchor, TimelineGap? fitGap, object origin)
        {
            if (!CanPaste)
                return Array.Empty<Guid>();

            var clip = Project.FromJson(s_clipboard);
            var rows = clip.Tracks.Select(t => t.Id).ToList();
            var newRows = 0;
            var refused = false;
            IReadOnlyList<Guid> none = Array.Empty<Guid>();
            var pasted = Mutate("Paste", ProjectChangeKind.Structural, null, origin, p =>
            {
                // a row a cut (or delete) took away comes back as itself, where it was, but only
                // here: in another project its id, group and place mean nothing
                var result = TimelineOps.Paste(p, clip, anchor, fitGap, restoreRows: s_clipboardOwner == _clipboardIdentity);
                newRows = result.NewRows;
                refused = result.Refused;
                return result.Pasted;
            }, failureValue: none);

            if (refused)
                StatusRaised?.Invoke(this, "Can't paste: a Speed effect is already there.");

            if (pasted.Count > 0)
            {
                SelectMany(pasted);
                var originsHere = rows.All(id => Project.Tracks.Any(t => t.Id == id));
                if (PasteStatus(newRows, originsHere, pasted) is { } status)
                    StatusRaised?.Invoke(this, status);
            }

            return pasted;
        }

        /// <summary>What a paste has to say for itself: that it made rows, and why if it was not
        /// simply that the origins are in another project, and that a pasted cursor has a stretch it
        /// will not draw on. Null when it has nothing to say.</summary>
        private string PasteStatus(int newRows, bool originsHere, IReadOnlyList<Guid> pasted)
        {
            var rows = (newRows, originsHere) switch
            {
                (0, _) => null,
                (1, true) => "Pasted on a new track: the original track is occupied here.",
                (1, false) => "Pasted on a new track.",
                (_, true) => $"Pasted on {newRows} new tracks: the original tracks are occupied here.",
                _ => $"Pasted on {newRows} new tracks.",
            };

            var ids = pasted.ToHashSet();
            var hostless = Project.Items.Any(i => i.Content is CursorContent && ids.Contains(i.Id)
                && TimelineOps.CursorHostSpans(Project, i).Sum(span => span.End - span.Start) < i.DurationTicks);
            var cursor = hostless ? "The pasted cursor shows only over a clip of its recording." : null;

            return rows != null && cursor != null ? rows + " " + cursor : rows ?? cursor;
        }

        /// <summary>Runs <paramref name="edit"/> on a throwaway copy of the project through the
        /// same post-edit steps <see cref="Mutate{T}"/> applies, and reports whether the result
        /// would both change something (the edit returned true) and pass validation — how a menu
        /// asks "would this work?" without touching the model or the undo stack.</summary>
        private bool DryRun(Func<Project, bool> edit)
        {
            var exemptBefore = CaptureExemptSpans(Project);
            var copy = Project.FromJson(Project.ToJson());
            if (!edit(copy))
                return false;

            FinishEdit(copy, exemptBefore);
            return copy.Validate().Count == 0;
        }

        // -------------------------------------------------------------------------------- groups
        // Groups only affect editing, never playback, so all of these are mapping changes.

        /// <summary>See <see cref="TimelineOps.CanMergeIntoGroup"/>.</summary>
        public bool CanGroupTracks(IEnumerable<Guid> trackIds) => TimelineOps.CanMergeIntoGroup(Project, trackIds);

        /// <summary>Whether any of these rows is in a group, so an ungroup would do something.</summary>
        public bool CanUngroupTracks(IEnumerable<Guid> trackIds)
        {
            var rows = trackIds.ToHashSet();
            return Project.Tracks.Any(t => t.GroupId != null && rows.Contains(t.Id));
        }

        /// <summary>Wraps <see cref="TimelineOps.MergeIntoGroup"/>: these rows and every row of any
        /// group they touch, as one group.</summary>
        public void GroupTracks(IEnumerable<Guid> trackIds, object origin = null)
        {
            var rows = Mutate("Group Tracks", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.MergeIntoGroup(p, trackIds));
            RaiseCountStatus("Grouped", rows);
        }

        /// <summary>Wraps <see cref="TimelineOps.UngroupTracks"/>: these rows out of their groups, and
        /// no others, though a group left with one row holding clips dissolves.</summary>
        public void UngroupTracks(IEnumerable<Guid> trackIds, object origin = null)
        {
            var rows = Mutate("Ungroup Track", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.UngroupTracks(p, trackIds));
            RaiseCountStatus("Ungrouped", rows);
        }

        /// <summary>Wraps <see cref="TimelineOps.UngroupAll"/>: every group these rows belong to,
        /// dissolved.</summary>
        public void UngroupAll(IEnumerable<Guid> trackIds, object origin = null)
        {
            var rows = Mutate("Ungroup All", ProjectChangeKind.Mapping, null, origin,
                p => TimelineOps.UngroupAll(p, trackIds));
            RaiseCountStatus("Ungrouped", rows);
        }

        private void RaiseCountStatus(string verb, int rows)
        {
            if (rows > 0)
                StatusRaised?.Invoke(this, rows == 1 ? $"{verb} 1 track." : $"{verb} {rows} tracks.");
        }

        // ---------------------------------------------------------------- tracks and properties

        /// <summary>Video rows' enable toggle. Structural: hiding a row changes which streams the
        /// player decodes.</summary>
        public void SetTrackHidden(Guid trackId, bool value, object origin = null) =>
            Mutate(value ? "Hide Track" : "Show Track", ProjectChangeKind.Structural, null, origin,
                p => RequireTrack(p, trackId).Hidden = value);

        /// <summary>Audio rows' enable toggle. Structural for the same reason as
        /// <see cref="SetTrackHidden"/>.</summary>
        public void SetTrackMuted(Guid trackId, bool value, object origin = null) =>
            Mutate(value ? "Mute Track" : "Unmute Track", ProjectChangeKind.Structural, null, origin,
                p => RequireTrack(p, trackId).Muted = value);

        /// <summary>Video rows' Lock Placement toggle (see <see cref="EditPlacement"/>). Mapping:
        /// nothing the player decodes changes, and the timeline re-reads its row badges on it.</summary>
        public void SetTrackPlacementLocked(Guid trackId, bool value, object origin = null) =>
            Mutate(value ? "Lock Placement" : "Unlock Placement", ProjectChangeKind.Mapping, null, origin,
                p => RequireTrack(p, trackId).PlacementLocked = value);

        /// <summary>Audio rows' AI-denoise toggle. Structural like <see cref="SetTrackMuted"/>:
        /// the flag decides whether the player decodes the raw stream or its denoise
        /// sidecar.</summary>
        public void SetTrackDenoise(Guid trackId, bool value, object origin = null) =>
            Mutate(value ? "Enable Denoise" : "Disable Denoise", ProjectChangeKind.Structural, null, origin,
                p => RequireTrack(p, trackId).Denoise = value);

        /// <summary>Sets the row's denoise dry/wet mix, clamped to 0..1 (NaN falls back to fully
        /// denoised). A mapping change — the blend is applied per sample over streams already
        /// decoded — coalesced per track so slider drags are one undo. Returns the strength
        /// actually stored.</summary>
        public double SetTrackDenoiseStrength(Guid trackId, double strength, object origin = null) =>
            Mutate("Denoise Strength", ProjectChangeKind.Mapping, $"denoise-strength:{trackId}", origin, p =>
            {
                strength = Double.IsNaN(strength) ? 1.0 : Math.Clamp(strength, 0, 1);
                RequireTrack(p, trackId).DenoiseStrength = strength;
                return strength;
            }, failureValue: 1.0);

        /// <summary>
        /// Duplicates a row: a paste of its clips where they already are. The row is occupied there,
        /// so the copy gets a new row directly above it, in no group: a duplicate is its own material,
        /// not a new member of the recording's group (a grouped copy would make every move and cut
        /// apply twice to the same content). Returns false for an unknown id or an empty row, and for
        /// the speed row, which is the one place the speed items can go and they are in the way.
        /// </summary>
        public bool DuplicateTrack(Guid trackId, object origin = null) =>
            Mutate("Duplicate Track", ProjectChangeKind.Structural, null, origin, p =>
            {
                var clips = p.Items.Where(i => i.TrackId == trackId).ToList();
                return clips.Count > 0 && TimelineOps.Paste(p, TimelineOps.Lift(p, clips.Select(i => i.Id)),
                    clips.Min(i => i.TimelineStartTicks)).Pasted.Count > 0;
            }, failureValue: false);

        /// <summary>Deletes a row and every item on it — no ripple, the span just empties. Its
        /// group's <i>other</i> rows are untouched: taking time out of all of them is
        /// <see cref="RippleDeleteItem"/>. Returns false for an unknown id.</summary>
        public bool DeleteTrack(Guid trackId, object origin = null) =>
            Mutate("Delete Track", ProjectChangeKind.Structural, null, origin, p =>
            {
                if (p.Tracks.RemoveAll(t => t.Id == trackId) == 0)
                    return false;

                p.Items.RemoveAll(i => i.TrackId == trackId);
                return true;
            }, failureValue: false);

        /// <summary>
        /// Moves a video row one place through the composite stack: <paramref name="towardsFront"/>
        /// raises it over the row it passes, otherwise it drops behind. Returns false — changing
        /// nothing — for an audio row (audio does not stack), a row already at the end it is being
        /// pushed towards, or an unknown id.
        ///
        /// <para>Because <see cref="Track.Order"/> is neither required to be unique nor contiguous,
        /// this renumbers every row rather than swapping two values: a swap between rows that
        /// happen to share an <c>Order</c> would be a no-op, and the <c>(Order, Id)</c> tie-break
        /// would silently decide the stacking instead of the user. Order is presentation-only, so
        /// renumbering costs nothing.</para>
        /// </summary>
        public bool MoveTrackLayer(Guid trackId, bool towardsFront, object origin = null) =>
            Mutate(towardsFront ? "Move Row Up" : "Move Row Down", ProjectChangeKind.Structural, null, origin,
                // ascending Order paints later, so "towards the front" is the next index up.
                p => Reorder(p, trackId, index => towardsFront ? index + 1 : index - 1, audioMoves: false),
                failureValue: false);

        /// <summary>
        /// Moves a row to an absolute position among the rows of its own kind — the drop of the
        /// track headers' drag-reorder, which cannot express itself as a run of one-step moves
        /// without pushing one undo entry per step. <paramref name="index"/> counts in the model's
        /// canonical ascending <c>(Order, Id)</c> order, so for video that is back-to-front (the
        /// <i>reverse</i> of the top-to-bottom rows the timeline draws — see
        /// <c>TimelineRowLayout.Build</c>) and 0 is the backmost layer.
        ///
        /// <para>Unlike <see cref="MoveTrackLayer"/> this accepts audio rows: their order is not a
        /// stacking order (audio does not composite) but it is the order the timeline lists them
        /// in, which is worth arranging. The pinned speed row is excluded from the index space
        /// and never moves. Returns false — changing nothing — for an unknown id, an index
        /// outside its group, or a move that lands where the row already is.</para>
        /// </summary>
        public bool MoveTrackToIndex(Guid trackId, int index, object origin = null) =>
            Mutate("Reorder Row", ProjectChangeKind.Structural, null, origin,
                p => Reorder(p, trackId, _ => index, audioMoves: true),
                failureValue: false);

        /// <summary>
        /// The shared body of both moves: lifts the row out of its kind's list, puts it back at
        /// <paramref name="targetOf"/>(current index) and renumbers. See <see cref="PlanReorder"/>
        /// for the index space.
        ///
        /// <para>Because <see cref="Track.Order"/> is neither required to be unique nor contiguous,
        /// this renumbers every row rather than swapping two values: a swap between rows that
        /// happen to share an <c>Order</c> would be a no-op, and the <c>(Order, Id)</c> tie-break
        /// would silently decide the stacking instead of the user. Order is presentation-only, so
        /// renumbering costs nothing.</para>
        /// </summary>
        private static bool Reorder(Project project, Guid trackId, Func<int, int> targetOf, bool audioMoves)
        {
            if (PlanReorder(project, trackId, targetOf, audioMoves) is not { } plan)
                return false;

            var order = 0;
            foreach (var track in plan.Video)
                track.Order = order++;
            // audio keeps its relative order and stays above every video Order, which is what
            // puts those rows at the bottom of the timeline.
            foreach (var track in plan.Audio)
                track.Order = order++;
            foreach (var track in plan.Speed)
                track.Order = order++;

            return true;
        }

        /// <summary>
        /// Works out the arrangement a move would leave — the three lists in their eventual
        /// ascending <see cref="Track.Order"/> — or null when the move is refused: an unknown id,
        /// the speed row, an index outside the group, or a move that lands where the row already
        /// is. <paramref name="targetOf"/> is given the row's current index in its group and returns
        /// where it goes once lifted out. Pure, so <see cref="CanMoveTrackLayer"/> can ask without a
        /// speculative mutation.
        /// </summary>
        private static (List<Track> Video, List<Track> Audio, List<Track> Speed)? PlanReorder(
            Project project, Guid trackId, Func<int, int> targetOf, bool audioMoves)
        {
            // the speed row is pinned: it never moves, nothing moves past it, and it sits outside
            // the layer-index space entirely (its Order is renumbered above everything below).
            var speed = project.Tracks.Where(t => TimelineOps.IsSpeedTrack(project, t))
                                      .OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
            var video = project.Tracks.Where(t => t.Kind != TrackKind.Audio && !speed.Contains(t))
                                      .OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
            var audio = project.Tracks.Where(t => t.Kind == TrackKind.Audio)
                                      .OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();

            var group = video;
            var index = video.FindIndex(t => t.Id == trackId);
            if (index < 0)
            {
                if (!audioMoves)
                    return null;

                group = audio;
                index = audio.FindIndex(t => t.Id == trackId);
                if (index < 0)
                    return null;
            }

            var target = targetOf(index);
            if (target < 0 || target >= group.Count || target == index)
                return null;

            var moved = group[index];
            group.RemoveAt(index);
            group.Insert(target, moved);
            return (video, audio, speed);
        }

        /// <summary>Whether <see cref="MoveTrackLayer"/> would do anything — the enablement the
        /// timeline's context menu needs, without a speculative mutation. Always false for the
        /// pinned speed row (the same plan <see cref="Reorder"/> applies).</summary>
        public bool CanMoveTrackLayer(Guid trackId, bool towardsFront) =>
            PlanReorder(Project, trackId, index => towardsFront ? index + 1 : index - 1, audioMoves: false) != null;

        /// <summary>Renames a row. Coalesced per track so typing in the header textbox is one undo
        /// entry, not one per keystroke.</summary>
        public void RenameTrack(Guid trackId, string name, object origin = null) =>
            Mutate("Rename Track", ProjectChangeKind.Mapping, $"rename-track:{trackId}", origin,
                p => RequireTrack(p, trackId).Name = name);

        /// <summary>
        /// The write path for one clip's own fields: applies <paramref name="edit"/> to the item and
        /// runs the full pipeline around it. Not for its place on the canvas, which is
        /// <see cref="EditPlacement"/>'s. Consecutive calls sharing a non-null
        /// <paramref name="coalesceKey"/> within <see cref="CoalesceWindowMs"/> merge into one undo
        /// entry (spinner mashing). Pass <paramref name="structural"/> when the edit changes what
        /// the player must decode (it rarely does — transforms, volume and transitions are all
        /// mapping changes).
        /// </summary>
        public void EditItem(Guid itemId, Action<Item> edit, string coalesceKey = null,
            bool structural = false, object origin = null)
        {
            ArgumentNullException.ThrowIfNull(edit);

            Mutate("Edit", structural ? ProjectChangeKind.Structural : ProjectChangeKind.Mapping,
                coalesceKey, origin, p => edit(RequireItem(p, itemId)));
        }

        /// <summary>The inspector's effect write: replaces the item's <see cref="Item.Effect"/>
        /// (null clears it; the stored effect is a clone, so the caller's instance stays its own).
        /// Structural exactly when the matte need changes — a kind moving to or from
        /// BgBlur/BgRemove changes which sidecar streams the player consumes, while an amount
        /// tweak or a plain blur toggle is a mapping change. Coalesced per item so dial drags are
        /// one undo.</summary>
        public void SetItemEffect(Guid itemId, VideoEffect effect, object origin = null)
        {
            var current = Project.Items.FirstOrDefault(i => i.Id == itemId)?.Effect;
            var structural = VideoEffect.NeedsMatte(current?.Kind ?? VideoEffectKind.None)
                != VideoEffect.NeedsMatte(effect?.Kind ?? VideoEffectKind.None);
            EditItem(itemId, i => i.Effect = effect?.Clone(), $"item-effect:{itemId}", structural, origin);
        }

        /// <summary>The multi-item form of <see cref="EditItem"/>: every id is edited inside one
        /// mutation, so a write that fans out over a row (the webcam placement) costs one pipeline run, one undo entry and one
        /// <see cref="ProjectChanged"/> — not one per item. Ids not in the project throw, exactly
        /// as they do for a single edit; an empty list is a no-op.</summary>
        public void EditItems(IReadOnlyList<Guid> itemIds, Action<Item> edit, string coalesceKey = null,
            bool structural = false, object origin = null)
        {
            ArgumentNullException.ThrowIfNull(itemIds);
            ArgumentNullException.ThrowIfNull(edit);
            if (itemIds.Count == 0)
                return;

            Mutate("Edit", structural ? ProjectChangeKind.Structural : ProjectChangeKind.Mapping,
                coalesceKey, origin, p =>
                {
                    foreach (var id in itemIds)
                        edit(RequireItem(p, id));
                });
        }

        /// <summary>
        /// The write for what belongs to a whole feed: applies <paramref name="edit"/> to the item
        /// and every other segment of its feed on the row, in one mutation. A recording row's items
        /// are the split segments of one continuous feed, and where that picture sits on the canvas,
        /// what it is masked or cropped to, and how a cursor or keys overlay is styled, are properties
        /// of the feed and not of a segment. The same feed is the same source stream on the same row
        /// (or, for an overlay, the same kind and source), so a clip pasted beside it from another
        /// recording keeps its own. Anything else is a feed of one.
        ///
        /// <para><paramref name="coalesceKey"/> is scoped to the feed, so a selection change inside
        /// the coalesce window cannot merge edits of two feeds into one undo entry. An id not in the
        /// project throws, as it does for <see cref="EditItem"/>.</para>
        /// </summary>
        public void EditFeed(Guid itemId, Action<Item> edit, string coalesceKey, object origin)
        {
            ArgumentNullException.ThrowIfNull(edit);

            var feed = FeedIds(Project, RequireItem(Project, itemId));
            EditItems(feed, edit, $"{coalesceKey}:{feed[0]}", structural: false, origin: origin);
        }

        /// <summary>
        /// <see cref="EditFeed"/> for what says where a clip sits on the canvas: position, size,
        /// rotation, aspect, crop, a line's endpoints, a text card's font size. The one gate of
        /// <see cref="Track.PlacementLocked"/>: on a locked row it returns false with no mutation, no
        /// undo entry and no event, and a caller that already showed the new value has to read the
        /// model back. Everything else about a locked clip stays editable, and goes through
        /// <see cref="EditFeed"/> or <see cref="EditItem"/>.
        /// </summary>
        public bool EditPlacement(Guid itemId, Action<Item> edit, string coalesceKey, object origin)
        {
            if (Project.TrackOf(RequireItem(Project, itemId)) is { PlacementLocked: true })
                return false;

            EditFeed(itemId, edit, coalesceKey, origin);
            return true;
        }

        private static List<Guid> FeedIds(Project project, Item item)
        {
            Func<Item, bool> sameFeed = item.Content switch
            {
                MediaContent media => i => i.Content is MediaContent m
                                           && m.SourceId == media.SourceId && m.StreamIndex == media.StreamIndex,
                InputOverlayContent overlay => i => i.Content is InputOverlayContent o
                                                    && o.GetType() == overlay.GetType() && o.SourceId == overlay.SourceId,
                _ => i => i.Id == item.Id,
            };

            return project.Items.Where(i => i.TrackId == item.TrackId && sameFeed(i)).Select(i => i.Id).ToList();
        }

        // -------------------------------------------------------------------------- add / import

        /// <summary>Adds a text card with the editor defaults — "Title", white, centered, sized
        /// against the canvas (8% of its height) — on the topmost video row with that span free
        /// (a fresh row when none is). Returns the live item, or null when the add was rolled
        /// back.</summary>
        public Item AddText(long startTicks, long durationTicks, object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Text", ProjectChangeKind.Structural, null, origin, p =>
            {
                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = FindOrCreateFreeVideoTrack(p, startTicks, durationTicks).Id,
                    TimelineStartTicks = startTicks,
                    DurationTicks = durationTicks,
                    Content = new TextContent
                    {
                        Text = "Title",
                        Size = p.Output.HeightPx * 0.08,
                        Color = "#FFFFFFFF",
                        Align = TextAlign.Center,
                    },
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>Adds an image item at half canvas width, centered, on the topmost free video
        /// row (a fresh row when none is). Returns the live item, or null when rolled back.</summary>
        public Item AddImage(string path, long startTicks, long durationTicks, object origin = null)
        {
            if (String.IsNullOrEmpty(path))
                throw new ArgumentException("The image path is empty.", nameof(path));

            Item created = null;
            var committed = Mutate("Add Image", ProjectChangeKind.Structural, null, origin, p =>
            {
                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = FindOrCreateFreeVideoTrack(p, startTicks, durationTicks).Id,
                    TimelineStartTicks = startTicks,
                    DurationTicks = durationTicks,
                    Content = new ImageContent { Path = path },
                    Transform = new Transform { Scale = 0.5 },
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>
        /// Adds an obscure box (<see cref="ObscureContent"/>, at the image editor's default mode
        /// and strength) on the topmost free video row (a fresh row when none is) — topmost so it
        /// hides everything under it from the start; the user lifts what should stay crisp above
        /// it by reordering rows. The box starts centered at a third of the canvas each way, with
        /// its height written out explicitly: it has no aspect ratio of its own, so like
        /// <see cref="AddBackground"/>'s wallpaper it lives in the free-sized "ScaleY set" state
        /// from birth. Returns the live item, or null when rolled back.
        /// </summary>
        public Item AddObscure(long startTicks, long durationTicks, object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Obscure", ProjectChangeKind.Structural, null, origin, p =>
            {
                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = FindOrCreateFreeVideoTrack(p, startTicks, durationTicks).Id,
                    TimelineStartTicks = startTicks,
                    DurationTicks = durationTicks,
                    Content = new ObscureContent(),
                    Transform = new Transform { Scale = DefaultObscureExtent, ScaleY = DefaultObscureExtent },
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>A fresh obscure box's width and height, as fractions of the canvas's.</summary>
        public const double DefaultObscureExtent = 1.0 / 3;

        /// <summary>
        /// Adds a shape (<see cref="ShapeContent"/>) on the topmost free video row (a fresh row
        /// when none is), centered and square in output pixels: <see cref="DefaultShapeExtent"/>
        /// of the canvas wide, its height written out so the box is square, free-sized from birth
        /// like <see cref="AddObscure"/>'s box. The outline is the image editor's red, its width
        /// seeded from the output size (6 px at 1080p, 4 at 720p, 12 at 4K, never under 2) the way
        /// <see cref="AddText"/> sizes a card against the canvas. A line kind is built as that
        /// square and then converted (<see cref="Composition.ShapeLineLayout.ConvertKind"/>), so
        /// an arrow added here looks exactly like a rectangle turned into one: corner to corner
        /// across the box, inset by the head's reach. Returns the live item, or null when rolled
        /// back.
        /// </summary>
        public Item AddShape(long startTicks, long durationTicks, ShapeKind kind = ShapeKind.Rectangle,
            object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Shape", ProjectChangeKind.Structural, null, origin, p =>
            {
                var (width, height) = Composition.ShapeLineLayout.OutputCanvas(p.Output);
                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = FindOrCreateFreeVideoTrack(p, startTicks, durationTicks).Id,
                    TimelineStartTicks = startTicks,
                    DurationTicks = durationTicks,
                    Content = new ShapeContent { StrokeWidth = Math.Max(2, Math.Round(height / 180)) },
                    Transform = new Transform
                    {
                        Scale = DefaultShapeExtent,
                        ScaleY = DefaultShapeExtent * width / height,
                    },
                };
                Composition.ShapeLineLayout.ConvertKind(created, kind, p.Output);
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>A fresh shape's width, as a fraction of the canvas width; its height is set so
        /// the box is square in pixels.</summary>
        public const double DefaultShapeExtent = 0.25;

        /// <summary>
        /// Adds a wallpaper from the embedded library (<see cref="Composition.BackgroundCatalog"/>)
        /// on a <b>new</b> video row behind the picture: a backdrop is the surface everything else
        /// sits on, so it never lands on an existing row and never goes through
        /// <see cref="FindOrCreateFreeVideoTrack"/>, which hunts the frontmost free row. The item
        /// starts at the size of the video, i.e. the whole canvas (a wallpaper has no intrinsic
        /// size and cover-fits whatever box it is given), rather than <see cref="AddImage"/>'s
        /// half width: an image arrives as an object to place, a background arrives already
        /// covering the frame, which is the state a shrunken recording is then revealed against.
        /// Returns the live item, or null when rolled back.
        /// </summary>
        public Item AddBackground(long startTicks, long durationTicks, object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Background", ProjectChangeKind.Structural, null, origin, p =>
            {
                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = InsertBackgroundTrack(p).Id,
                    TimelineStartTicks = startTicks,
                    DurationTicks = durationTicks,
                    // Content takes its own defaults: style "big-sur", theme null (the style's
                    // own default), speed 1.
                    Content = new BackgroundContent(),
                    // The transform is the default placement (centered, Scale 1) with the height
                    // written out explicitly instead of left to derive. FrameComposer.DrawBackground
                    // boxes a wallpaper at Scale * canvasWidth by (ScaleY ?? Scale) * canvasHeight,
                    // so ScaleY = 1 draws the very same canvas-filling box a null would; what the
                    // explicit value changes is the editor's reading of the item. A background has
                    // no aspect ratio of its own (the art is cover-fitted into whatever box it is
                    // given) and offers no aspect preset, so it lives permanently in the state the
                    // inspector's "Unlocked" tile puts a picture in: an explicit height, no ratio
                    // held, both axes sized apart. That state is spelled "ScaleY set, Aspect null"
                    // throughout the editor (SelectedItemViewModel.SyncAspect, the gizmo's free
                    // corner resize, the Width and Height rows), and seeding it here means a
                    // freshly added background is already in it, with nothing for the panel to
                    // convert on first selection.
                    Transform = new Transform { ScaleY = 1.0 },
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>
        /// Adds a speed effect item on <b>the</b> speed row — found by content, created above
        /// everything when the project has none, and shared by every later speed change: a second
        /// one goes in the gap between the existing items, not on a second row. The item is placed
        /// in the free stretch the playhead sits in (see <see cref="PlaceInsert"/>), so a playhead
        /// parked at the end of the recording backs the clip off the end instead of leaving a
        /// sliver nobody can grab. Refused — returning null — exactly when
        /// <see cref="CanAddSpeedEffect"/> is false: the playhead is inside an existing speed item,
        /// or the free stretch around it is shorter than <see cref="TimelineOps.MinSegmentTicks"/>.
        /// </summary>
        public Item AddSpeedEffect(long startTicks, long durationTicks, object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Speed", ProjectChangeKind.Structural, null, origin, p =>
            {
                if (!TryFindSpeedGap(p, startTicks, out var gapStart, out var gapEnd, out var at)
                    || !PlaceInsert(at, durationTicks, gapStart, gapEnd, out var start, out var duration))
                    return;

                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = (TimelineOps.FindSpeedTrack(p) ?? InsertSpeedTrack(p)).Id,
                    TimelineStartTicks = start,
                    DurationTicks = duration,
                    Content = new SpeedContent(),
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>Whether <see cref="AddSpeedEffect"/> would place an item at
        /// <paramref name="startTicks"/> — the add-speed command's CanExecute. Unlike the other
        /// add-a-row buttons this is not single-use: the speed row is unique, but a project may
        /// carry any number of speed items on it, so what decides the button is whether the
        /// playhead is standing in a gap wide enough to hold one.</summary>
        public bool CanAddSpeedEffect(long startTicks) =>
            TryFindSpeedGap(Project, startTicks, out _, out _, out _);

        /// <summary>The free stretch of the speed row that <paramref name="startTicks"/> falls in:
        /// <paramref name="gapStart"/>/<paramref name="gapEnd"/> are the neighbouring speed items'
        /// edges (0 and the content end where there is no neighbour) and <paramref name="at"/> is
        /// the requested instant clamped into the project. False when the instant is inside an
        /// existing speed item, or the project has no content to hang an effect on — effect items
        /// do not extend the project, so anything past the content end would be unreachable on the
        /// timeline.</summary>
        private static bool TryFindSpeedGap(Project project, long startTicks, out long gapStart,
            out long gapEnd, out long at)
        {
            gapStart = 0;
            gapEnd = project?.GetDurationTicks() ?? 0;
            at = 0;
            if (gapEnd < TimelineOps.MinSegmentTicks)
                return false;

            at = Math.Clamp(startTicks, 0, gapEnd - TimelineOps.MinSegmentTicks);

            var track = TimelineOps.FindSpeedTrack(project);
            if (track == null)
                return true;

            foreach (var other in project.Items)
            {
                if (other.TrackId != track.Id)
                    continue;
                if (other.Covers(at))
                    return false;
                if (other.TimelineEndTicks <= at)
                    gapStart = Math.Max(gapStart, other.TimelineEndTicks);
                else
                    gapEnd = Math.Min(gapEnd, other.TimelineStartTicks);
            }

            return gapEnd - gapStart >= TimelineOps.MinSegmentTicks;
        }

        /// <summary>
        /// Places an inserted item of <paramref name="durationTicks"/> inside the free stretch
        /// <c>[windowStart, windowEnd)</c>, preferring <paramref name="preferredStart"/> (the
        /// playhead). The item grows forward from there as far as the window allows, exactly as it
        /// always did — but once less than <see cref="TimelineOps.MinInsertTicks"/> is left in
        /// front of the playhead the item is <i>backed off the end</i> of the window instead of
        /// being squeezed into what remains, because a clip narrower than its own trim handles
        /// cannot be grabbed, dragged or trimmed back out to a useful size. A window shorter than
        /// that minimum is taken whole; one shorter than <see cref="TimelineOps.MinSegmentTicks"/>
        /// holds nothing and returns false.
        /// </summary>
        private static bool PlaceInsert(long preferredStart, long durationTicks, long windowStart,
            long windowEnd, out long start, out long duration)
        {
            start = windowStart;
            duration = 0;

            var window = windowEnd - windowStart;
            if (window < TimelineOps.MinSegmentTicks)
                return false;

            var minimum = Math.Min(TimelineOps.MinInsertTicks, window);
            start = Math.Clamp(preferredStart, windowStart, windowEnd);

            if (windowEnd - start >= minimum)
            {
                duration = Math.Clamp(durationTicks, minimum, windowEnd - start);
                return true;
            }

            duration = Math.Clamp(durationTicks, minimum, window);
            start = windowEnd - duration;
            return true;
        }

        /// <summary>Adds a zoom effect item. It joins the topmost existing zoom row when the playhead
        /// stands in a free stretch of that row wide enough for a full-size item; otherwise (no
        /// zoom row yet, or a zoom already under the playhead) it goes on a <b>new</b> zoom row
        /// composited above the whole video block — a zoom applies to the rows beneath it, and a
        /// new one starts by covering all of them (drag the row down to narrow its reach). This is
        /// the voice take's rule (see <see cref="FindReusableVoiceTrack"/>). Returns the live
        /// item, or null when rolled back.</summary>
        public Item AddZoomEffect(long startTicks, long durationTicks, object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Zoom", ProjectChangeKind.Structural, null, origin, p =>
            {
                // placed exactly as AddSpeedEffect does, inside the free stretch of the row it
                // lands on (the whole content span on a new row): effect items don't extend the
                // project, so anything past the content end would be unreachable, and a playhead
                // at the very end backs the item off it rather than shaving it down to something
                // unclickable.
                long start, duration;
                var track = FindReusableZoomTrack(p, startTicks, out var gapStart, out var gapEnd);
                if (track != null)
                {
                    if (!PlaceInsert(startTicks, durationTicks, gapStart, gapEnd, out start, out duration))
                        return;
                }
                else
                {
                    if (!PlaceInsert(startTicks, durationTicks, 0, p.GetDurationTicks(), out start, out duration))
                        return;
                    track = InsertEffectTrackOnTop(p, "Zoom");
                }

                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = track.Id,
                    TimelineStartTicks = start,
                    DurationTicks = duration,
                    Content = new ZoomContent(),
                };
                p.Items.Add(created);
            });
            return committed ? created : null;
        }

        /// <summary>The topmost zoom row when the playhead (clamped into the content) stands in a
        /// free stretch of it at least <see cref="TimelineOps.MinInsertTicks"/> wide — narrower
        /// than that, the item would have to be squeezed or shoved off the playhead, so a new row
        /// is the better home. <paramref name="gapStart"/>/<paramref name="gapEnd"/> are that
        /// stretch's edges. Null when the project has no zoom row or the stretch is too short.</summary>
        private static Track FindReusableZoomTrack(Project project, long startTicks, out long gapStart, out long gapEnd)
        {
            gapStart = 0;
            gapEnd = project.GetDurationTicks();

            var track = project.Tracks
                .Where(t => t.Kind == TrackKind.Effect &&
                            project.Items.Any(i => i.TrackId == t.Id && i.Content is ZoomContent))
                .OrderByDescending(t => t.Order)
                .FirstOrDefault();
            if (track == null || gapEnd < TimelineOps.MinSegmentTicks)
                return null;

            var at = Math.Clamp(startTicks, 0, gapEnd - TimelineOps.MinSegmentTicks);
            foreach (var other in project.Items)
            {
                if (other.TrackId != track.Id)
                    continue;
                if (other.Covers(at))
                    return null;
                if (other.TimelineEndTicks <= at)
                    gapStart = Math.Max(gapStart, other.TimelineEndTicks);
                else
                    gapEnd = Math.Min(gapEnd, other.TimelineStartTicks);
            }

            return gapEnd - gapStart >= TimelineOps.MinInsertTicks ? track : null;
        }

        /// <summary>Whether the project already carries the (single) speed row. Not what gates the
        /// add-speed command — the row holds any number of items, so that is
        /// <see cref="CanAddSpeedEffect"/>.</summary>
        public bool HasSpeedTrack => TimelineOps.FindSpeedTrack(Project) != null;

        // ------------------------------------------------------------------- input overlay rows

        /// <summary>
        /// Adds a cursor overlay row for the first recording that can take one
        /// (<see cref="CanAddCursorTrack"/>): a <see cref="TrackKind.Video"/> track named "Cursor"
        /// directly above that recording's screen row (and above its keyboard row when that is what
        /// sits there) and in its group, carrying one <see cref="CursorContent"/> item per screen
        /// segment, each with its segment's span and clock. Returns the first live item, or null
        /// when no recording can.
        /// </summary>
        public Item AddCursorTrack(object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Cursor", ProjectChangeKind.Structural, null, origin,
                p => { created = AddInputOverlayTrack(p, cursor: true); });
            return committed ? created : null;
        }

        /// <summary>The keyboard counterpart of <see cref="AddCursorTrack"/>: a row named "Keys"
        /// directly above the screen row, one <see cref="KeyboardContent"/> item per screen
        /// segment.</summary>
        public Item AddKeyboardTrack(object origin = null)
        {
            Item created = null;
            var committed = Mutate("Add Keys", ProjectChangeKind.Structural, null, origin,
                p => { created = AddInputOverlayTrack(p, cursor: false); });
            return committed ? created : null;
        }

        /// <summary>How long a keystroke row takes to arrive or leave, as
        /// <see cref="AddKeyboardTrack"/> writes it — the same 300ms the inspector's animation
        /// spinners default to.</summary>
        private const long KeyboardRowTransitionTicks = 300 * TimeSpan.TicksPerMillisecond;

        /// <summary>Whether some recording can take a cursor row: its capture data exists, it has a
        /// screen clip on the timeline, and it has no cursor clip anywhere — by content, so the flag
        /// flips back on the moment its last cursor clip goes.</summary>
        public bool CanAddCursorTrack => OverlaySource(Project, cursor: true) != null;

        /// <summary>Whether some recording can take a keys row; see
        /// <see cref="CanAddCursorTrack"/>.</summary>
        public bool CanAddKeyboardTrack => OverlaySource(Project, cursor: false) != null;

        /// <summary>True when any source carries input-capture data whose file exists — what
        /// tells the add commands' tips why they are disabled. The existence probe is cached per path:
        /// the flag is polled from CanExecute refreshes, and a sidecar neither appears nor
        /// disappears mid-session.</summary>
        public bool HasInputCapture
        {
            get
            {
                foreach (var source in Project.Sources)
                {
                    if (!String.IsNullOrEmpty(source.InputCapturePath) &&
                        InputCaptureFileExists(source.InputCapturePath))
                        return true;
                }
                return false;
            }
        }

        private readonly Dictionary<string, bool> _inputCaptureExists =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private bool InputCaptureFileExists(string path)
        {
            if (!_inputCaptureExists.TryGetValue(path, out var exists))
                _inputCaptureExists[path] = exists = File.Exists(path);
            return exists;
        }

        /// <summary>The recording an add of this kind goes to: the first with existing capture data
        /// and a screen clip that has no clip of this kind. A deleted clip counts as a choice, so a
        /// recording that kept any of its cursor clips is not offered a second row.</summary>
        private Source OverlaySource(Project project, bool cursor) =>
            project.Sources.FirstOrDefault(s =>
                !String.IsNullOrEmpty(s.InputCapturePath) && InputCaptureFileExists(s.InputCapturePath)
                && ScreenRowOf(project, s) != null
                && !project.Items.Any(i => IsOverlayOf(i, s, cursor)));

        private static bool IsOverlayOf(Item item, Source source, bool cursor) =>
            item.Content is InputOverlayContent overlay && overlay.SourceId == source.Id
            && overlay is CursorContent == cursor;

        /// <summary>The backmost video row playing the recording's <b>screen stream</b>. The webcam
        /// row plays the same source (a different stream), and the user may have ordered it behind
        /// the screen row: an overlay row inserted above that would compose under the screen
        /// frame, invisibly.</summary>
        private static Track ScreenRowOf(Project project, Source source) =>
            project.Tracks
                .Where(t => t.Kind == TrackKind.Video && project.Items.Any(i =>
                    i.TrackId == t.Id && Composition.FrameComposer.PlaysScreen(source, i)))
                .OrderBy(t => t.Order).ThenBy(t => t.Id)
                .FirstOrDefault();

        /// <summary>The shared body of both overlay factories. Returns the first created item, or
        /// null when no recording can take the row (see <see cref="OverlaySource"/>).</summary>
        private Item AddInputOverlayTrack(Project project, bool cursor)
        {
            var source = OverlaySource(project, cursor);
            if (source == null)
                return null;

            var screen = ScreenRowOf(project, source);

            var segments = project.Items
                .Where(i => i.TrackId == screen.Id && Composition.FrameComposer.PlaysScreen(source, i))
                .OrderBy(i => i.TimelineStartTicks).ToList();

            // directly above the screen row, which leaves a keys row below a cursor row already
            // there. A cursor row goes above this recording's keys row if that is what sits there.
            var rows = project.Tracks.OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
            var next = rows.ElementAtOrDefault(rows.IndexOf(screen) + 1);
            var below = cursor && next != null && project.Items.Any(i => i.TrackId == next.Id && IsOverlayOf(i, source, cursor: false))
                ? next
                : screen;
            var track = new Track
            {
                Id = Guid.NewGuid(),
                Kind = TrackKind.Video,
                Name = cursor ? "Cursor" : "Keys",
                // the overlay joins the screen row's group. A screen row with none gets a fresh
                // one shared with the overlay: a drag of either starts out bringing the other.
                GroupId = screen.GroupId ??= Guid.NewGuid(),
            };
            TimelineOps.InsertTrackAt(project, track, below.Order + 1);

            Item first = null;
            foreach (var segment in segments)
            {
                var clock = (MediaContent)segment.Content;
                var item = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = track.Id,
                    TimelineStartTicks = segment.TimelineStartTicks,
                    DurationTicks = segment.DurationTicks,
                    Content = cursor
                        ? new CursorContent { SourceId = source.Id, SourceInTicks = clock.SourceInTicks, Speed = clock.Speed, Freeze = clock.Freeze }
                        : new KeyboardContent { SourceId = source.Id, SourceInTicks = clock.SourceInTicks, Speed = clock.Speed, Freeze = clock.Freeze },
                    // keyboard blocks anchor bottom-center at half canvas width; the cursor's
                    // position is data-driven and ignores the transform entirely.
                    Transform = cursor
                        ? new Transform()
                        : new Transform { X = 0.5, Y = 0.85, Scale = 0.5 },
                    // a themed glyph needs a shadow to read over light and dark alike, so a cursor
                    // row starts with one (the native style ignores it — see
                    // FrameComposer.DrawCursorItem). A keystroke block draws its own pill and does not.
                    Surround = cursor
                        ? Surround.Create(SurroundKind.Shadow, cursor: true)
                        : null,
                    // on a keyboard row entry/exit animate each keystroke ROW rather than the
                    // block (see FrameComposer.DrawKeyboard): rows slide up into place as they
                    // push the older ones along, and fade away once they have been read.
                    Entry = cursor ? null : new Transition
                    {
                        Kind = TransitionKind.SlideUp,
                        DurationTicks = KeyboardRowTransitionTicks,
                        Easing = TransitionEasing.CubicInOut,
                    },
                    Exit = cursor ? null : new Transition
                    {
                        Kind = TransitionKind.Fade,
                        DurationTicks = KeyboardRowTransitionTicks,
                        Easing = TransitionEasing.CubicInOut,
                    },
                };
                project.Items.Add(item);
                first ??= item;
            }
            return first;
        }

        /// <summary>
        /// Imports an external media file as an overlay: one new <see cref="Source"/> with the
        /// probed streams (mapped exactly as a recording's are), one new track per stream — video
        /// rows stacked above the existing video rows, audio rows at the bottom — and one item per
        /// stream starting at <paramref name="startTicks"/>. The rows share a fresh group
        /// when there is more than one, so the file's streams move as one; video items default to
        /// half canvas width, centered. One undo entry restores all of it. Returns the live items
        /// (empty when the probe had no usable streams or the import was rolled back).
        ///
        /// <paramref name="silentAudioStreams"/> names, by mp4 stream index, the audio streams
        /// that hold nothing (<c>AudioSilenceScan.FindSilentStreams</c>, run by the caller off the
        /// UI thread beside the probe): they get no row. The source still lists them — it
        /// describes the file — and the group counts only the rows actually made.
        ///
        /// The <b>first</b> file into a project that has never held any (a blank project, started
        /// from the Video button rather than opened onto a recording) defines it instead: the
        /// output canvas, frame rate and sample rate are taken from the media, and its video lands
        /// at 1:1 rather than as a half-canvas overlay. An untouched blank canvas is a placeholder,
        /// not a choice — and it is still resizable afterwards like any other.
        /// </summary>
        public IReadOnlyList<Item> ImportMedia(string path, MediaProbeResult probe, long startTicks,
            IReadOnlyCollection<int> silentAudioStreams = null, object origin = null)
        {
            if (String.IsNullOrEmpty(path))
                throw new ArgumentException("The media path is empty.", nameof(path));
            ArgumentNullException.ThrowIfNull(probe);

            var streams = MapStreams(probe);
            if (streams.Count == 0)
                return Array.Empty<Item>();

            var created = new List<Item>();
            var committed = Mutate("Import Media", ProjectChangeKind.Structural, null, origin, p =>
            {
                // nothing has ever been in this project: this file defines its output (see the
                // remarks). Read before the source below joins the list.
                var defines = p.Sources.Count == 0;

                var source = new Source { Id = Guid.NewGuid(), Path = path, Streams = streams };
                p.Sources.Add(source);

                var baseName = System.IO.Path.GetFileNameWithoutExtension(path);
                if (String.IsNullOrWhiteSpace(baseName))
                    baseName = "Import";

                var videoStreams = streams.Where(s => s.Kind == StreamKind.Video).ToList();
                var audioStreams = streams.Where(s => s.Kind == StreamKind.Audio
                                                      && silentAudioStreams?.Contains(s.Index) != true).ToList();

                // only multi-row imports are grouped: a group of one has nothing to keep in sync.
                var group = videoStreams.Count + audioStreams.Count > 1 ? Guid.NewGuid() : (Guid?)null;

                for (var i = 0; i < videoStreams.Count; i++)
                {
                    // successive video streams stack upward, the whole file above what was there.
                    var track = InsertVideoTrackOnTop(p,
                        videoStreams.Count == 1 ? baseName : $"{baseName} {i + 1}");
                    track.GroupId = group;

                    // the file that defines the project fills the canvas it just set; anything
                    // imported over existing material is an overlay.
                    var fills = defines && i == 0 && AdoptOutput(p, videoStreams[i], probe);
                    created.Add(NewImportItem(track, source, videoStreams[i], probe, startTicks,
                        fills ? null : new Transform { Scale = 0.5 }));
                }

                for (var i = 0; i < audioStreams.Count; i++)
                {
                    var track = InsertAudioTrackBelow(p,
                        audioStreams.Count == 1 ? baseName : $"{baseName} {i + 1}");
                    track.GroupId = group;
                    created.Add(NewImportItem(track, source, audioStreams[i], probe, startTicks, null));
                }

                p.Items.AddRange(created);
            });
            return committed ? created : Array.Empty<Item>();
        }

        /// <summary>
        /// Points a source at a new file, replacing its stream descriptions with the reprobed
        /// ones. Tolerant of a file that no longer matches: a stream the new file is missing keeps
        /// its old description (items referencing it stay valid; playback of it fails soft), and
        /// extra streams are added when their index is free. Returns a note per mismatch — empty
        /// means the new file matched cleanly. A null <paramref name="reprobe"/> updates the path
        /// only.
        /// </summary>
        public IReadOnlyList<string> RelinkSource(Guid sourceId, string newPath,
            MediaProbeResult reprobe, object origin = null)
        {
            if (String.IsNullOrEmpty(newPath))
                throw new ArgumentException("The new source path is empty.", nameof(newPath));

            var notes = new List<string>();
            Mutate("Relink Source", ProjectChangeKind.Structural, null, origin, p =>
            {
                var source = p.Sources.FirstOrDefault(s => s.Id == sourceId)
                    ?? throw new ArgumentException($"Source {sourceId} is not in the project.", nameof(sourceId));

                source.Path = newPath;
                if (reprobe == null)
                    return;

                var fresh = MapStreams(reprobe);
                var updated = new List<SourceStream>();
                foreach (var old in source.Streams)
                {
                    var match = fresh.FirstOrDefault(n => n.Index == old.Index && n.Kind == old.Kind);
                    if (match != null)
                    {
                        updated.Add(match);
                        fresh.Remove(match);
                    }
                    else
                    {
                        updated.Add(old);
                        notes.Add($"The new file has no {old.Kind} stream at index {old.Index}; keeping the original description.");
                    }
                }

                foreach (var extra in fresh)
                {
                    if (updated.All(s => s.Index != extra.Index))
                        updated.Add(extra);
                    notes.Add($"The new file has an extra {extra.Kind} stream at index {extra.Index}.");
                }

                source.Streams = updated;
            });
            return notes;
        }

        /// <summary>
        /// Drops a source and everything that plays it: every item referencing it, and any track
        /// those items left empty, as <see cref="PruneEmptiedTracks"/> takes them for a delete. The
        /// missing-media dialog's "Remove"; one undo entry restores
        /// source, items and rows together. False means no such source (or nothing changed).
        /// </summary>
        public bool RemoveSource(Guid sourceId, object origin = null) =>
            Mutate("Remove Media", ProjectChangeKind.Structural, null, origin, p =>
            {
                var source = p.Sources.FirstOrDefault(s => s.Id == sourceId);
                if (source == null)
                    return false;

                var touched = p.Items.Where(i => PlaysSource(i, sourceId))
                                     .Select(i => i.TrackId).ToHashSet();
                p.Items.RemoveAll(i => PlaysSource(i, sourceId));
                p.Sources.Remove(source);
                p.Tracks.RemoveAll(t => touched.Contains(t.Id) && p.Items.All(i => i.TrackId != t.Id));
                return true;
            }, failureValue: false);

        /// <summary>
        /// Disables (hides video rows / mutes audio rows) or re-enables every row that plays
        /// <paramref name="sourceId"/>, in one mutation — the missing-media dialog's "Skip", and
        /// the symmetric restore a later Locate performs so the rows a skip hid come back with the
        /// file. One undo entry (and one player rebuild) however many streams the source has; a
        /// no-op when the rows are already in the requested state.
        /// </summary>
        public void SetSourceRowsEnabled(Guid sourceId, bool enabled, object origin = null) =>
            Mutate(enabled ? "Show Media" : "Skip Media", ProjectChangeKind.Structural, null, origin, p =>
            {
                var trackIds = p.Items.Where(i => PlaysSource(i, sourceId))
                                      .Select(i => i.TrackId).ToHashSet();
                foreach (var track in p.Tracks)
                {
                    if (!trackIds.Contains(track.Id))
                        continue;

                    if (track.Kind == TrackKind.Audio)
                        track.Muted = !enabled;
                    else
                        track.Hidden = !enabled;
                }
            });

        /// <summary>The tracks carrying items that play <paramref name="sourceId"/> — the rows the
        /// missing-media dialog's "Skip" hides or mutes so the project still opens.</summary>
        public IReadOnlyList<Track> GetTracksForSource(Guid sourceId)
        {
            var trackIds = Project.Items.Where(i => PlaysSource(i, sourceId))
                                        .Select(i => i.TrackId).ToHashSet();
            return Project.Tracks.Where(t => trackIds.Contains(t.Id)).ToList();
        }

        /// <summary>The <b>referenced</b> sources whose file no longer exists on disk — what the
        /// window's missing-media dialog is built from, and what the render refuses to run without.
        /// A source no item plays is dead weight the composition never opens, so its file being
        /// gone blocks nothing. Live references into <see cref="Project"/>.</summary>
        public IReadOnlyList<Source> GetMissingSources() =>
            Project.Sources.Where(s => IsSourceReferenced(Project, s.Id) && !SourceFileExists(s)).ToList();

        /// <summary>True when at least one item plays a stream of this source (see
        /// <see cref="GetMissingSources"/>). Static because the render path checks a detached
        /// project snapshot, with no session in reach.</summary>
        public static bool IsSourceReferenced(Project project, Guid sourceId) =>
            project?.Items != null && project.Items.Any(i => PlaysSource(i, sourceId));

        /// <summary>A source with no path at all counts as missing — it can only have come from a
        /// hand-edited or half-written file, and nothing can open it.</summary>
        public static bool SourceFileExists(Source source) =>
            !String.IsNullOrEmpty(source?.Path) && File.Exists(source.Path);

        /// <summary>Whether the item consumes this source's data — media streams, and the input
        /// overlays that read its capture sidecar, so removing a source takes its cursor/keyboard
        /// rows with it rather than stranding items that fail validation.</summary>
        private static bool PlaysSource(Item item, Guid sourceId) =>
            item.Content is SourceClockContent clock && clock.SourceId == sourceId;

        // ------------------------------------------------------------------------------ undo/redo

        public bool CanUndo => _undo.Count > 0;

        public bool CanRedo => _redo.Count > 0;

        /// <summary>Restores the state before the newest undo entry, capturing the current state
        /// as its redo. The <see cref="Project"/> instance is replaced; selection is restored
        /// filtered to ids that still exist. Raises <see cref="ProjectChanged"/> as
        /// <see cref="ProjectChangeKind.Structural"/> — a restore can change anything.</summary>
        public void Undo()
        {
            if (_gesture != null)
                throw new InvalidOperationException("Cannot undo while a gesture is in progress.");
            if (_undo.Count == 0)
                return;

            var entry = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            _redo.Add(new UndoEntry
            {
                Label = entry.Label,
                BeforeJson = Project.ToJson(),
                BeforeSelection = SelectionSnapshot(),
                TimestampMs = Clock(),
            });

            RestoreHistoryState(entry);
        }

        /// <summary>Symmetric counterpart of <see cref="Undo"/>.</summary>
        public void Redo()
        {
            if (_gesture != null)
                throw new InvalidOperationException("Cannot redo while a gesture is in progress.");
            if (_redo.Count == 0)
                return;

            var entry = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            // pushed directly, not through PushUndo: this push must not clear the rest of the
            // redo stack, and it must never coalesce.
            _undo.Add(new UndoEntry
            {
                Label = entry.Label,
                BeforeJson = Project.ToJson(),
                BeforeSelection = SelectionSnapshot(),
                TimestampMs = Clock(),
            });

            RestoreHistoryState(entry);
        }

        // ---------------------------------------------------------------------------- persistence

        /// <summary>Writes any pending state through the persistence sink immediately — the
        /// window's close path, so a debounced save cannot be lost.</summary>
        public void FlushSave() => WritePendingSave();

        // ------------------------------------------------------------------------------- pipeline

        /// <summary>The one mutation pipeline (see the class remarks). Returns false when the
        /// mutation was rolled back by validation, true otherwise (including a no-op).</summary>
        private bool Mutate(string label, ProjectChangeKind kind, string coalesceKey, object origin,
            Action<Project> edit) =>
            Mutate<object>(label, kind, coalesceKey, origin, p =>
            {
                edit(p);
                return null;
            }, RollbackSentinel) != RollbackSentinel;

        private static readonly object RollbackSentinel = new object();

        /// <summary>Value-returning form of the pipeline. A validation rollback returns
        /// <paramref name="failureValue"/>; otherwise the edit's own result is returned, whether
        /// or not it changed anything.</summary>
        private T Mutate<T>(string label, ProjectChangeKind kind, string coalesceKey, object origin,
            Func<Project, T> edit, T failureValue = default)
        {
            var before = Project.ToJson();
            var beforeSelection = SelectionSnapshot();
            // inside a gesture the exempt clips are re-fit from the gesture's own starting
            // point (see EditGesture.ExemptBefore); a single mutation re-fits from its own
            var exemptBefore = _gesture?.ExemptBefore ?? CaptureExemptSpans(Project);

            T result;
            try
            {
                result = edit(Project);
                FinishEdit(Project, exemptBefore);
            }
            catch
            {
                // an exception out of the edit callback is a programming error, but it must not
                // strand a half-mutated model behind it.
                RestoreInPlace(before);
                throw;
            }

            var errors = Project.Validate();
            if (errors.Count > 0)
            {
                RestoreInPlace(before);
                ValidationFailed?.Invoke(this, new ValidationFailureEventArgs(label, errors));
                return failureValue;
            }

            var after = Project.ToJson();
            if (after == before)
                return result;

            FilterSelectionToLiveItems();

            if (_gesture != null)
            {
                if (kind > _gesture.Kind)
                    _gesture.Kind = kind;
                RaiseProjectChanged(ProjectChangeKind.Preview, origin ?? _gesture.Origin);
                return result;
            }

            PushUndo(new UndoEntry
            {
                Label = label,
                BeforeJson = before,
                BeforeSelection = beforeSelection,
                CoalesceKey = coalesceKey,
                TimestampMs = Clock(),
            });
            SchedulePersist(after);
            RaiseProjectChanged(kind, origin);
            return result;
        }

        /// <summary>What every edit ends with, inside its mutation so one undo restores all of it.
        /// Shared with <see cref="DryRun"/>, so a menu's answer cannot disagree with the edit.</summary>
        private void FinishEdit(Project project, ExemptSnapshot exemptBefore)
        {
            // every edit that can leave a group with a single row holding clips — a track deleted
            // or ungrouped, a row's last items cut — ends with the group dissolved.
            TimelineOps.CollapseLoneGroups(project);
            // a speed edit moved the output clock under the exempt clips: refit them to the real
            // time they cover.
            RefitExemptItems(project, exemptBefore);
            project.Normalize();
        }

        private void PushUndo(UndoEntry entry)
        {
            _redo.Clear();

            if (!_suppressCoalesce && entry.CoalesceKey != null && _undo.Count > 0)
            {
                var top = _undo[^1];
                if (top.CoalesceKey == entry.CoalesceKey &&
                    entry.TimestampMs - top.TimestampMs < CoalesceWindowMs)
                {
                    // the run's oldest before-state already spans this edit; sliding the timestamp
                    // keeps a steady stream of spinner clicks in one entry.
                    top.TimestampMs = entry.TimestampMs;
                    HistoryChanged?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            _undo.Add(entry);
            if (_undo.Count > UndoCapacity)
                _undo.RemoveAt(0);
            _suppressCoalesce = false;
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RestoreHistoryState(UndoEntry entry)
        {
            Project = Project.FromJson(entry.BeforeJson);
            SelectMany(entry.BeforeSelection);
            _suppressCoalesce = true;
            SchedulePersist(entry.BeforeJson);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            RaiseProjectChanged(ProjectChangeKind.Structural, null);
        }

        /// <summary>Restores serialized state into the live instance without replacing it — the
        /// rollback/cancel path, where consumers may hold the reference mid-interaction. Only
        /// undo/redo replace the instance.</summary>
        private void RestoreInPlace(string json)
        {
            var restored = Project.FromJson(json);
            Project.Version = restored.Version;
            Project.Output = restored.Output;
            Project.Sources = restored.Sources;
            Project.Tracks = restored.Tracks;
            Project.Items = restored.Items;
        }

        private void SchedulePersist(string json)
        {
            if (_persist == null)
                return;

            _pendingSaveJson = json;
            _saveScheduler(WritePendingSave);
        }

        /// <summary>Latest-wins: however many scheduled callbacks the host coalesced or reordered,
        /// whichever runs first writes the newest state and the rest find nothing to do.</summary>
        private void WritePendingSave()
        {
            var json = _pendingSaveJson;
            if (json == null)
                return;

            _pendingSaveJson = null;
            _persist.Write(Encoding.UTF8.GetBytes(json));
        }

        private void RaiseProjectChanged(ProjectChangeKind kind, object origin)
        {
            _changeStamp++;
            ProjectChanged?.Invoke(this, new ProjectChangedEventArgs(kind, origin));
        }

        // ------------------------------------------------------------------- speed warp exemption

        /// <summary>One exempt clip's extent as a snapshot remembers it: where it started, how many
        /// output ticks it covered (its real-time length, the truth the re-fit preserves), and the
        /// project duration it had (what a drag that returns to its starting mapping puts
        /// back).</summary>
        internal readonly record struct ExemptSpan(Guid ItemId, long StartTicks, long OutputSpan, long DurationTicks);

        /// <summary>The exempt clips' extents under one warp, captured before a mutation (or a
        /// gesture) so the re-fit after it can tell whether the mapping moved and by how
        /// much.</summary>
        internal sealed class ExemptSnapshot
        {
            public TimeWarp Warp { get; init; }

            public List<ExemptSpan> Spans { get; init; }

            /// <summary>The real-time length the snapshot remembers for the item, or null when it
            /// was not an exempt clip then.</summary>
            public long? OutputSpanOf(Item item)
            {
                foreach (var span in Spans)
                {
                    if (span.ItemId == item.Id)
                        return span.OutputSpan;
                }

                return null;
            }
        }

        /// <summary>Snapshots every exempt clip's output-clock extent, or null when the project
        /// has none, the common case, which then costs nothing per mutation (no warp is even
        /// built).</summary>
        internal static ExemptSnapshot CaptureExemptSpans(Project project)
        {
            List<ExemptSpan> spans = null;
            TimeWarp warp = null;
            foreach (var item in project.Items)
            {
                if (!TimelineOps.IsExempt(item.Content))
                    continue;

                warp ??= TimeWarp.Build(project);
                (spans ??= new List<ExemptSpan>()).Add(new ExemptSpan(item.Id, item.TimelineStartTicks,
                    warp.OutputSpan(item.TimelineStartTicks, item.TimelineEndTicks), item.DurationTicks));
            }

            return spans == null ? null : new ExemptSnapshot { Warp = warp, Spans = spans };
        }

        /// <summary>
        /// The re-fit rule: an exempt clip's real-time (output) span is the truth and its
        /// project duration is derived from it, so once a mutation has moved the warp's mapping
        /// (a speed item added, moved, trimmed, re-factored, ramped, deleted, hidden) every clip
        /// that was exempt before and still is gets <c>DurationTicks = ToProject(ToOutput(start)
        /// + span) - start</c> under the new warp. Nothing happens while the mapping is
        /// unchanged: a trim of the clip itself, say, must keep the trim. Inside a gesture the
        /// snapshot is the gesture's starting state, so a drag that arrives back at its starting
        /// mapping restores the starting durations rather than leaving an intermediate re-fit.
        /// A clip a single mutation cut (a ripple leaves it its start and shortens it) re-fits the
        /// real time it has left, since the rest is gone: only inside a gesture can a shorter clip
        /// be a step's end-trim instead.
        /// </summary>
        private void RefitExemptItems(Project project, ExemptSnapshot before)
        {
            if (before == null)
                return;

            var warp = TimeWarp.Build(project);
            if (warp.MappingEquals(before.Warp))
            {
                if (_gesture is not { ExemptRefitApplied: true })
                    return;

                foreach (var span in before.Spans)
                {
                    var item = project.Items.FirstOrDefault(i => i.Id == span.ItemId);
                    if (TimelineOps.IsExempt(item?.Content))
                        item.DurationTicks = span.DurationTicks;
                }
                _gesture.ExemptRefitApplied = false;
                return;
            }

            foreach (var span in before.Spans)
            {
                var item = project.Items.FirstOrDefault(i => i.Id == span.ItemId);
                if (!TimelineOps.IsExempt(item?.Content))
                    continue;

                var wasCut = _gesture == null && item.TimelineStartTicks == span.StartTicks
                                              && item.DurationTicks < span.DurationTicks;
                TimelineOps.FitExemptItem(project, warp, item, wasCut
                    ? before.Warp.OutputSpan(span.StartTicks, item.TimelineEndTicks)
                    : span.OutputSpan);
            }
            if (_gesture != null)
                _gesture.ExemptRefitApplied = true;
        }

        // ------------------------------------------------------------------------- voice takes

        /// <summary>The name a row created for a voice take carries.</summary>
        public const string VoiceTrackName = "Voice";

        /// <summary>The undo label a take is recorded under: the row it created (if any) and
        /// the clip it produced read as this one entry.</summary>
        public const string RecordVoiceLabel = "Record Voice";

        /// <summary>The voice take in progress, or null: the row the take will land on, where it
        /// started and how much project time it has covered so far (see
        /// <see cref="UpdateVoiceTake"/>). The timeline draws it as a growing ghost clip.</summary>
        public VoiceTakeGhost VoiceTakeGhost { get; private set; }

        /// <summary>Raised whenever <see cref="VoiceTakeGhost"/> changes: appears, grows, or
        /// goes away. Deliberately not a <see cref="ProjectChanged"/>: the ghost is not part of
        /// the model, and a project-change per meter tick would push a fresh snapshot through
        /// the player for nothing.</summary>
        public event EventHandler VoiceTakeGhostChanged;

        /// <summary>True between <see cref="BeginVoiceTake"/> and its finish or cancel.</summary>
        public bool IsVoiceTakeActive => _voiceTake != null;

        private sealed class VoiceTake
        {
            public Guid Id { get; init; }

            public Guid TrackId { get; init; }

            public long StartTicks { get; init; }

            /// <summary>The undo entry that created the take's row, or null when an existing
            /// row was reused: what the finish folds its own entry into, and what a cancel
            /// pops.</summary>
            public UndoEntry TrackEntry { get; init; }

            /// <summary>The redo stack as it stood before the row was created (creating it is
            /// a mutation, which clears redo), or null when there was nothing to keep. A
            /// cancel that pops the row's entry puts this back, so a take that never happened
            /// leaves the history exactly as it found it.</summary>
            public List<UndoEntry> RedoBefore { get; init; }
        }

        /// <summary>A take cancelled while a gesture was open: its row cannot come out inside
        /// the gesture (the removal would fold into the drag), so it comes out when the
        /// gesture ends (see <see cref="DiscardPendingVoiceTrack"/>).</summary>
        private VoiceTake _voiceDiscardPending;

        /// <summary>
        /// Starts a voice take at <paramref name="startTicks"/> (project time) and decides its
        /// row now: the row the last take of this session landed on, when it still exists and no
        /// clip on it covers the start instant (a start within a frame of the end of a clip there
        /// moves to that end, see <see cref="ResumeAfterLastTake"/>); otherwise a new audio row named
        /// <see cref="VoiceTrackName"/> at the bottom of the timeline, created undoably (one
        /// <see cref="RecordVoiceLabel"/> entry, which the finish shares). Publishes the
        /// <see cref="VoiceTakeGhost"/> on that row with zero length. Refused (throws) while
        /// another take or a gesture is open.
        /// </summary>
        public Guid BeginVoiceTake(long startTicks, object origin = null)
        {
            if (_voiceTake != null)
                throw new InvalidOperationException("A voice take is already in progress.");
            if (_gesture != null)
                throw new InvalidOperationException($"Gesture '{_gesture.Label}' is still in progress.");

            startTicks = ResumeAfterLastTake(Project, Math.Max(0, startTicks));
            var track = FindReusableVoiceTrack(Project, startTicks);
            UndoEntry entry = null;
            List<UndoEntry> redoBefore = null;
            if (track == null)
            {
                redoBefore = _redo.Count > 0 ? new List<UndoEntry>(_redo) : null;
                Track created = null;
                var committed = Mutate(RecordVoiceLabel, ProjectChangeKind.Structural, null, origin,
                    p => { created = InsertAudioTrackBelow(p, VoiceTrackName); });
                if (!committed)
                    throw new InvalidOperationException("The voice row could not be added to the project.");

                track = created;
                entry = _undo.Count > 0 ? _undo[^1] : null;
            }

            _voiceTake = new VoiceTake
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                StartTicks = startTicks,
                TrackEntry = entry,
                RedoBefore = redoBefore,
            };
            SetVoiceGhost(new VoiceTakeGhost(track.Id, startTicks, 0));
            return _voiceTake.Id;
        }

        /// <summary>Grows the ghost: <paramref name="elapsedOutputTicks"/> is how long the take
        /// has been recording on the output clock (real time), which under the current warp
        /// covers <c>ToProject(ToOutput(start) + elapsed) - start</c> project ticks.</summary>
        public void UpdateVoiceTake(Guid takeId, long elapsedOutputTicks)
        {
            var take = RequireVoiceTake(takeId);
            var duration = VoiceTakeDuration(CurrentWarp, take.StartTicks, elapsedOutputTicks);
            if (VoiceTakeGhost is { } ghost && ghost.TrackId == take.TrackId && ghost.DurationTicks == duration)
                return;

            SetVoiceGhost(new VoiceTakeGhost(take.TrackId, take.StartTicks, duration));
        }

        /// <summary>
        /// Ends the take with its recording: registers <paramref name="wavPath"/> as a source
        /// (exactly as <see cref="ImportMedia"/> would) and adds one clip playing its audio
        /// stream, flagged <see cref="MediaContent.SpeedWarpExempt"/>, from the take's start
        /// for the project span its <paramref name="elapsedOutputTicks"/> of real time covers
        /// (the stream's probed duration when that is not positive; never shorter than
        /// <see cref="TimelineOps.MinSegmentTicks"/>). The clip lands on the row the take began
        /// on unless a clip there now overlaps it, in which case a fresh
        /// <see cref="VoiceTrackName"/> row is added: nothing already on the timeline is ever
        /// trimmed or covered. The row (if the take created one) and the clip make one undo
        /// entry; the row is remembered as where the next take goes; the new clip is selected.
        /// Returns the live item, or null when the recording carries no audio stream or the add
        /// was rolled back; the take is over either way. Refused (throws, with the take still
        /// open) while a gesture is in progress: a clip added inside a drag would be folded
        /// into the drag's preview, unrecorded and lost with its cancel, so the host waits for
        /// the drag to end and calls again.
        /// </summary>
        public Item FinishVoiceTake(Guid takeId, string wavPath, MediaProbeResult probe, long elapsedOutputTicks,
            object origin = null)
        {
            var take = RequireVoiceTake(takeId);
            if (_gesture != null)
                throw new InvalidOperationException($"Gesture '{_gesture.Label}' is still in progress.");
            if (String.IsNullOrEmpty(wavPath))
                throw new ArgumentException("The recording path is empty.", nameof(wavPath));
            ArgumentNullException.ThrowIfNull(probe);

            var streams = MapStreams(probe);
            var audio = streams.FirstOrDefault(s => s.Kind == StreamKind.Audio);
            if (audio == null)
            {
                CancelVoiceTake(takeId);
                return null;
            }

            var outputSpan = elapsedOutputTicks > 0 ? elapsedOutputTicks
                : audio.DurationTicks > 0 ? audio.DurationTicks
                : probe.DurationTicks;
            var warp = CurrentWarp;

            Item created = null;
            var committed = Mutate(RecordVoiceLabel, ProjectChangeKind.Structural, null, origin, p =>
            {
                var source = new Source { Id = Guid.NewGuid(), Path = wavPath, Streams = streams };
                p.Sources.Add(source);

                var duration = Math.Max(TimelineOps.MinSegmentTicks,
                    VoiceTakeDuration(warp, take.StartTicks, outputSpan));
                var track = p.Tracks.FirstOrDefault(t => t.Id == take.TrackId && t.Kind == TrackKind.Audio);
                if (track == null || RowOverlaps(p, track.Id, take.StartTicks, duration))
                    track = InsertAudioTrackBelow(p, VoiceTrackName);

                created = new Item
                {
                    Id = Guid.NewGuid(),
                    TrackId = track.Id,
                    TimelineStartTicks = take.StartTicks,
                    DurationTicks = duration,
                    Content = new MediaContent
                    {
                        SourceId = source.Id,
                        StreamIndex = audio.Index,
                        SourceInTicks = 0,
                        SpeedWarpExempt = true,
                    },
                };
                p.Items.Add(created);
            });

            _voiceTake = null;
            SetVoiceGhost(null);

            if (!committed)
            {
                DiscardVoiceTrack(take);
                return null;
            }

            MergeVoiceUndo(take);
            _lastVoiceTrackId = created.TrackId;
            Select(created.Id);
            return created;
        }

        /// <summary>Abandons the take: the ghost goes away and a row <see cref="BeginVoiceTake"/>
        /// created comes out again, together with its undo entry (and the redo stack that
        /// entry displaced), so nothing of the take is left behind. A reused row is untouched.
        /// Never refused: under an open gesture the row stays until the gesture ends and comes
        /// out then.</summary>
        public void CancelVoiceTake(Guid takeId)
        {
            var take = RequireVoiceTake(takeId);
            _voiceTake = null;
            SetVoiceGhost(null);
            DiscardVoiceTrack(take);
        }

        private VoiceTake RequireVoiceTake(Guid takeId)
        {
            if (_voiceTake == null || _voiceTake.Id != takeId)
                throw new InvalidOperationException($"Voice take {takeId} is not in progress.");
            return _voiceTake;
        }

        private void SetVoiceGhost(VoiceTakeGhost ghost)
        {
            if (Equals(VoiceTakeGhost, ghost))
                return;

            VoiceTakeGhost = ghost;
            VoiceTakeGhostChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The project span a take covers: it records on the output clock, so its
        /// elapsed real time is laid onto the project through the warp from its start.</summary>
        private static long VoiceTakeDuration(TimeWarp warp, long startTicks, long elapsedOutputTicks) =>
            Math.Max(0, warp.ProjectEndOf(startTicks, Math.Max(0, elapsedOutputTicks)) - startTicks);

        /// <summary>
        /// A start less than one frame before the end of a clip on the last take's row moves to
        /// that end, so a take recorded straight after another continues on its row. The player
        /// parks a paused playhead on a frame of the footage, so the re-seek to a finished take's
        /// end lands up to a frame early, inside the take, which would otherwise send the next
        /// take to a new row. The frame is the material's (<see cref="GetNativeFrameRate"/>, which
        /// the paused position follows), else the output's.
        /// </summary>
        private long ResumeAfterLastTake(Project project, long startTicks)
        {
            if (_lastVoiceTrackId is not Guid id)
                return startTicks;

            var covering = project.Items.FirstOrDefault(i => i.TrackId == id && i.Covers(startTicks));
            if (covering == null)
                return startTicks;

            var (num, den) = GetNativeFrameRate(project) ?? (project.Output.FpsNum, project.Output.FpsDen);
            if (num <= 0 || den <= 0)
                return startTicks;

            var frameTicks = TimeSpan.TicksPerSecond * den / num;
            return covering.TimelineEndTicks - startTicks < frameTicks ? covering.TimelineEndTicks : startTicks;
        }

        /// <summary>The row the last take landed on, when it is still an audio row of the
        /// project and no clip on it covers <paramref name="startTicks"/>; null otherwise (a
        /// first take, a deleted row, or a clip already under the playhead).</summary>
        private Track FindReusableVoiceTrack(Project project, long startTicks)
        {
            if (_lastVoiceTrackId is not Guid id)
                return null;

            var track = project.Tracks.FirstOrDefault(t => t.Id == id && t.Kind == TrackKind.Audio);
            if (track == null || project.Items.Any(i => i.TrackId == id && i.Covers(startTicks)))
                return null;

            return track;
        }

        /// <summary>Whether any item on the row overlaps <c>[start, start + duration)</c>.</summary>
        private static bool RowOverlaps(Project project, Guid trackId, long startTicks, long durationTicks)
        {
            var end = startTicks + durationTicks;
            return project.Items.Any(i => i.TrackId == trackId &&
                                          i.TimelineStartTicks < end && startTicks < i.TimelineEndTicks);
        }

        /// <summary>Folds the finish's undo entry into the one that created the take's row, so
        /// the two read as one <see cref="RecordVoiceLabel"/> step. Only when the two sit
        /// together at the top of the stack: an edit made between them keeps its own place, and
        /// then the take undoes in two steps rather than swallowing that edit.</summary>
        private void MergeVoiceUndo(VoiceTake take)
        {
            if (take.TrackEntry == null || _undo.Count < 2 || !ReferenceEquals(_undo[^2], take.TrackEntry))
                return;

            // the row entry's before-state precedes both; dropping the clip entry leaves it
            // describing the whole take
            _undo.RemoveAt(_undo.Count - 1);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Removes the row <see cref="BeginVoiceTake"/> created when it is still empty.
        /// When its undo entry is still on top the removal pops that entry too and puts back
        /// the redo stack the entry cleared (the take never happened); otherwise the removal is
        /// an ordinary undoable delete. Under an open gesture the removal waits for the
        /// gesture's end (see <see cref="DiscardPendingVoiceTrack"/>).</summary>
        private void DiscardVoiceTrack(VoiceTake take)
        {
            if (take.TrackEntry == null)
                return;

            if (_gesture != null)
            {
                _voiceDiscardPending = take;
                return;
            }

            var stillEmpty = Project.Tracks.Any(t => t.Id == take.TrackId) &&
                             Project.Items.All(i => i.TrackId != take.TrackId);
            if (!stillEmpty)
                return;

            var onTop = _undo.Count > 0 && ReferenceEquals(_undo[^1], take.TrackEntry);
            var committed = Mutate(RecordVoiceLabel, ProjectChangeKind.Structural, null, null,
                p => { p.Tracks.RemoveAll(t => t.Id == take.TrackId); });
            if (!committed || !onTop || _undo.Count < 2 || !ReferenceEquals(_undo[^2], take.TrackEntry))
                return;

            _undo.RemoveRange(_undo.Count - 2, 2);
            if (take.RedoBefore != null)
                _redo.AddRange(take.RedoBefore);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The end of a gesture: a take cancelled while it was open gets its row
        /// removed now, as an ordinary <see cref="DiscardVoiceTrack"/> (which pops the row's
        /// entry when the gesture left it on top, and is an undoable delete otherwise).</summary>
        private void DiscardPendingVoiceTrack()
        {
            var take = _voiceDiscardPending;
            if (take == null)
                return;

            _voiceDiscardPending = null;
            DiscardVoiceTrack(take);
        }

        // -------------------------------------------------------------------- selection internals

        /// <summary>The selection as ids: both the public view and what undo entries store.</summary>
        private Guid[] SelectionSnapshot() => _selectedIds.ToArray();

        /// <summary>Drops selected ids that no longer resolve to an item — run after every
        /// committed mutation so a delete cannot leave a ghost selection.</summary>
        private void FilterSelectionToLiveItems()
        {
            if (_selectedIds.Count == 0)
                return;

            if (_selectedIds.RemoveWhere(id => Project.Items.All(i => i.Id != id)) > 0)
                SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        // ----------------------------------------------------------------------- model helpers

        /// <summary>
        /// Where a newly added text card or image goes: the <b>frontmost</b> video row when it has
        /// <c>[startTicks, startTicks + durationTicks)</c> free, otherwise a fresh "Overlay" row
        /// above everything. A new item is always composed in front of what is already there —
        /// dropping it onto a lower free row instead would put it behind content the user can see,
        /// which reads as an add that did nothing.
        ///
        /// <para>Hidden rows are never candidates, for the same reason: an item added to
        /// a hidden row is composed by nothing (the webcam row is Hidden on every fresh edit that
        /// never enabled the overlay). Cursor/keyboard rows are never candidates either: they hold
        /// one kind of clip (<see cref="TimelineOps.CanHost"/>). A grouped frontmost row
        /// gets a fresh row instead, since a card on it would be time-linked to the recording, and so
        /// does a placement-locked one, since the card could not be put where the user wants it. Those
        /// checks come after choosing the frontmost row and not before, or a grouped import above a
        /// free row would put the card behind it. Reuse is still the common case — a second card at
        /// a different time lands on the same overlay row rather than stacking up empty ones.</para>
        /// </summary>
        private static Track FindOrCreateFreeVideoTrack(Project project, long startTicks, long durationTicks)
        {
            var end = startTicks + durationTicks;
            var frontmost = project.Tracks.Where(t => t.Kind == TrackKind.Video && !t.Hidden
                                                      && !project.Items.Any(i => i.TrackId == t.Id && i.Content is InputOverlayContent))
                                          .OrderByDescending(t => t.Order)
                                          .ThenByDescending(t => t.Id)
                                          .FirstOrDefault();

            if (frontmost is { GroupId: null, PlacementLocked: false } && !project.Items.Any(i => i.TrackId == frontmost.Id &&
                    i.TimelineStartTicks < end && startTicks < i.TimelineEndTicks))
                return frontmost;

            return InsertVideoTrackOnTop(project, "Overlay");
        }

        /// <summary>Adds a video track composited above every existing video row, shifting the
        /// orders of whatever sits at or above the slot (the audio rows) down a row.</summary>
        private static Track InsertVideoTrackOnTop(Project project, string name)
        {
            var videoOrders = project.Tracks.Where(t => t.Kind == TrackKind.Video)
                                            .Select(t => t.Order).ToList();
            var order = videoOrders.Count > 0 ? videoOrders.Max() + 1 : 0;
            return TimelineOps.InsertTrackAt(project, new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video, Name = name }, order);
        }

        /// <summary>
        /// Adds the row a new background lands on (<see cref="TimelineOps.OrderBehindPicture"/>):
        /// not simply "order 0", because a wallpaper covers the canvas, so a second one placed
        /// behind the first would be completely occluded and the button would read as doing
        /// nothing. Only where a row is <i>created</i>: nothing pins it there afterwards, and
        /// dragging a backdrop in front of the picture is a legitimate edit.
        /// </summary>
        private static Track InsertBackgroundTrack(Project project) =>
            TimelineOps.InsertTrackAt(project, new Track { Id = Guid.NewGuid(), Kind = TrackKind.Video, Name = "Background" },
                TimelineOps.OrderBehindPicture(project));

        /// <summary>Adds an audio row at the bottom of the timeline: above every existing row
        /// except the pinned speed row, which stays on top: that one (and only that one) is
        /// shifted up, as the other insert helpers renumber. Where an imported file's audio and
        /// a voice take both land.</summary>
        private static Track InsertAudioTrackBelow(Project project, string name) =>
            TimelineOps.InsertTrackAt(project, new Track { Id = Guid.NewGuid(), Kind = TrackKind.Audio, Name = name },
                TimelineOps.OrderAfterAudioRows(project));

        /// <summary>Adds a zoom row composited above the whole video block — video and zoom rows
        /// alike — shifting whatever sits at or above the slot (the audio rows and the speed row)
        /// up one, exactly as <see cref="InsertVideoTrackOnTop"/> renumbers.</summary>
        private static Track InsertEffectTrackOnTop(Project project, string name) =>
            TimelineOps.InsertTrackAt(project, new Track { Id = Guid.NewGuid(), Kind = TrackKind.Effect, Name = name },
                TimelineOps.OrderAbovePictureRows(project));

        /// <summary>Adds <b>the</b> speed row, ordered above every existing row: it is excluded
        /// from z-order and paint entirely, and keeping it on top means the video and audio
        /// blocks never step over it.</summary>
        private static Track InsertSpeedTrack(Project project) =>
            TimelineOps.InsertTrackAt(project, new Track { Id = Guid.NewGuid(), Kind = TrackKind.Effect, Name = "Speed" },
                TimelineOps.OrderAboveEverything(project));


        /// <summary>The rows holding at least one clip, taken before an edit that removes clips so
        /// that <see cref="PruneEmptiedTracks"/> can tell which rows the edit emptied.</summary>
        private static HashSet<Guid> RowsHoldingClips(Project project) =>
            project.Items.Select(i => i.TrackId).ToHashSet();

        /// <summary>Removes the rows the edit emptied: those in <paramref name="heldBefore"/> that hold
        /// no clip now. A row goes with its last clip, whatever made it, because an empty row says
        /// nothing about what it is for (the timeline reads a row's kind from its clips). A row that
        /// was empty already (a voice take's row before its first take, say) is not the edit's to
        /// remove. A paste in the same session brings a removed row back (<see cref="PasteClipboard"/>).</summary>
        private static void PruneEmptiedTracks(Project project, HashSet<Guid> heldBefore) =>
            project.Tracks.RemoveAll(t => heldBefore.Contains(t.Id) && project.Items.All(i => i.TrackId != t.Id));

        /// <summary>Probe → <see cref="SourceStream"/> list, video then audio — the identical
        /// mapping <see cref="RecordingProject.Build"/> applies to a recording's own streams.</summary>
        private static List<SourceStream> MapStreams(MediaProbeResult probe)
        {
            var streams = new List<SourceStream>();
            foreach (var v in probe.VideoStreams ?? Array.Empty<VideoStreamProbe>())
                streams.Add(new SourceStream
                {
                    Index = v.StreamIndex,
                    Kind = StreamKind.Video,
                    Width = v.Width,
                    Height = v.Height,
                    PixelAspectNum = v.SampleAspectNum,
                    PixelAspectDen = v.SampleAspectDen,
                    AvgFrameRateNum = v.AvgFrameRateNum,
                    AvgFrameRateDen = v.AvgFrameRateDen,
                    IsVariableFrameRate = v.IsVariableFrameRate,
                    StartTimeTicks = v.StartTimeTicks,
                    DurationTicks = v.DurationTicks,
                });
            foreach (var a in probe.AudioStreams ?? Array.Empty<AudioStreamProbe>())
                streams.Add(new SourceStream
                {
                    Index = a.StreamIndex,
                    Kind = StreamKind.Audio,
                    DurationTicks = a.DurationTicks,
                });
            return streams;
        }

        /// <summary>Points the output canvas, frame rate and sample rate at the media that is
        /// defining the project (see <see cref="ImportMedia"/>). False — leaving the canvas alone —
        /// when the stream declares no usable size, which is the one case where the placeholder is
        /// still the better answer. The canvas takes the stream's <b>displayed</b> size: a file
        /// stored at 720×720 with 3:4 pixels defines a 540×720 project, since the output has square
        /// pixels and the picture must land on it undistorted.</summary>
        private static bool AdoptOutput(Project project, SourceStream video, MediaProbeResult probe)
        {
            if (video.Width <= 0 || video.Height <= 0)
                return false;

            project.Output.WidthPx = ClampOutputDimension((int)Math.Round(video.DisplayWidth));
            project.Output.HeightPx = ClampOutputDimension((int)Math.Round(video.DisplayHeight));

            if (video.AvgFrameRateNum > 0 && video.AvgFrameRateDen > 0)
            {
                project.Output.FpsNum = video.AvgFrameRateNum;
                project.Output.FpsDen = video.AvgFrameRateDen;
            }

            var rate = probe.AudioStreams?.Count > 0 ? probe.AudioStreams.Max(a => a.SampleRate) : 0;
            if (rate > 0)
                project.Output.SampleRate = rate;

            return true;
        }

        private static Item NewImportItem(Track track, Source source, SourceStream stream,
            MediaProbeResult probe, long startTicks, Transform transform)
        {
            // the stream's own duration, the container's when the stream carries none, and a
            // visible trimmable default when neither is known.
            var duration = stream.DurationTicks > 0 ? stream.DurationTicks
                : probe.DurationTicks > 0 ? probe.DurationTicks
                : TimeSpan.FromSeconds(5).Ticks;

            return new Item
            {
                Id = Guid.NewGuid(),
                TrackId = track.Id,
                TimelineStartTicks = startTicks,
                DurationTicks = duration,
                Content = new MediaContent
                {
                    SourceId = source.Id,
                    StreamIndex = stream.Index,
                    SourceInTicks = 0,
                },
                Transform = transform ?? new Transform(),
            };
        }

        private static Track RequireTrack(Project project, Guid trackId)
        {
            var track = project.Tracks.FirstOrDefault(t => t.Id == trackId);
            if (track == null)
                throw new ArgumentException($"Track {trackId} is not in the project.", nameof(trackId));

            return track;
        }

        private static Item RequireItem(Project project, Guid itemId)
        {
            var item = project.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null)
                throw new ArgumentException($"Item {itemId} is not in the project.", nameof(itemId));

            return item;
        }

        /// <summary>One undo (or redo) step: the complete serialized state — and selection — from
        /// before the labeled operation ran.</summary>
        private sealed class UndoEntry
        {
            public string Label { get; init; }

            public string BeforeJson { get; init; }

            public Guid[] BeforeSelection { get; init; }

            public string CoalesceKey { get; init; }

            /// <summary><see cref="Environment.TickCount64"/> at push time — the coalesce window's
            /// reference point, slid forward as edits merge in.</summary>
            public long TimestampMs { get; set; }
        }
    }
}
