using System;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;

namespace Prisc.VideoSDK.Playback
{
    /// <summary>
    /// Small bounded queue of decoded frames between a track's decode thread and its present
    /// thread. Slots own preallocated AVFrames; the decode thread reserves a slot, moves the
    /// decoded frame's ref in, and commits with pts+serial; the present thread peeks the oldest
    /// committed slot, decides (present / drop / stale), and releases it.
    ///
    /// Each slot also owns a persistent CPU picture for hardware frames (see
    /// <see cref="PooledDownloadTarget"/>): a GPU surface is downloaded straight into its slot's
    /// buffer, which outlives <see cref="Release"/>, rather than into freshly allocated memory per
    /// frame.
    /// </summary>
    internal sealed unsafe class FrameQueue : IDisposable
    {
        /// <summary>Reading = peeked by the present thread and possibly mid-sws_scale; only
        /// <see cref="Release"/> may free it (a concurrent <see cref="Flush"/> must leave it
        /// alone or the frame's buffers would be unref'd under the scaler).</summary>
        internal enum SlotState { Free, Writing, Ready, Reading }

        private struct Slot
        {
            public AVFrame* Frame;

            /// <summary>The slot's persistent download buffer (see
            /// <see cref="PooledDownloadTarget"/>). <see cref="Frame"/> holds a reference to it
            /// while a downloaded picture is queued; this frame keeps it across releases.</summary>
            public AVFrame* Pool;
            public SlotState State;
            public long Sequence;
            public int Serial;
            public long PtsTicks;
            public bool Eof;
        }

        private readonly object _sync = new object();
        private readonly Slot[] _slots;
        private long _nextSequence;
        private long _poolAllocations;
        private bool _stopped;
        private bool _disposed;

        public FrameQueue(int capacity = 4)
        {
            _slots = new Slot[capacity];
            for (int i = 0; i < capacity; i++)
            {
                _slots[i].Frame = ffmpeg.av_frame_alloc();
                _slots[i].Pool = ffmpeg.av_frame_alloc(); // the shell only; buffers on first use
                if (_slots[i].Frame == null || _slots[i].Pool == null)
                    throw new OutOfMemoryException("av_frame_alloc failed");
            }
        }

        public int ReadyCount
        {
            get
            {
                lock (_sync)
                {
                    int n = 0;
                    for (int i = 0; i < _slots.Length; i++)
                        if (_slots[i].State == SlotState.Ready || _slots[i].State == SlotState.Reading)
                            n++;
                    return n;
                }
            }
        }

        /// <summary>Blocks until a slot is free (backpressure = decode-ahead bound). Returns the
        /// slot index, or -1 when stopped. The slot's AVFrame is clean and ready to move into.</summary>
        public int Reserve()
        {
            lock (_sync)
            {
                while (true)
                {
                    if (_stopped)
                        return -1;
                    for (int i = 0; i < _slots.Length; i++)
                    {
                        if (_slots[i].State == SlotState.Free)
                        {
                            _slots[i].State = SlotState.Writing;
                            return i;
                        }
                    }

                    Monitor.Wait(_sync);
                }
            }
        }

        public AVFrame* GetFrame(int slot) => _slots[slot].Frame;

        /// <summary>Times a slot's download buffer has been (re)allocated over the queue's
        /// lifetime — diagnostic: steady playback of one stream allocates once per slot.</summary>
        public long PoolAllocations => Interlocked.Read(ref _poolAllocations);

        /// <summary>
        /// The persistent CPU picture a hardware frame for the reserved <paramref name="slot"/> is
        /// downloaded into (GitHub #187): <paramref name="width"/>x<paramref name="height"/> in
        /// <paramref name="format"/> (the surface's NV12/P010 software format). The caller
        /// transfers into it, then <c>av_frame_ref</c>s it into <see cref="GetFrame"/> and commits;
        /// <see cref="Release"/> unrefs only that reference, so the buffer survives for the
        /// slot's next frame. Measured on 1440p D3D11VA, downloading into fresh memory cost
        /// 3.7-5.2 ms a frame against 2.4-3.0 ms into a reused buffer — presumably because a
        /// fresh multi-megabyte allocation is new pages the OS has to fault in on the first
        /// write, every frame.
        ///
        /// Allocated on first use and re-allocated when the size or format changes (a stream
        /// switching resolution, a fallback decoder). Also re-allocated if anything still holds a
        /// reference to the old buffer (it is not writable): the download must never overwrite a
        /// picture someone may still read — nothing does today, as the slot's own reference is
        /// dropped before the slot can be reserved again. Returns null when allocation fails.
        /// Decode thread, with the slot reserved (Writing), so nothing else touches it.
        /// </summary>
        public AVFrame* PooledDownloadTarget(int slot, int width, int height, AVPixelFormat format)
        {
            var pool = _slots[slot].Pool;
            bool fits = pool->buf[0] != null
                        && pool->width == width && pool->height == height && pool->format == (int)format
                        && ffmpeg.av_frame_is_writable(pool) != 0;
            if (fits)
                return pool;

            ffmpeg.av_frame_unref(pool); // resets the fields, so set them after
            pool->width = width;
            pool->height = height;
            pool->format = (int)format;
            if (ffmpeg.av_frame_get_buffer(pool, 0) < 0)
            {
                ffmpeg.av_frame_unref(pool);
                return null;
            }

            Interlocked.Increment(ref _poolAllocations);
            return pool;
        }

        /// <summary>
        /// Drops every slot's download buffer (see <see cref="PooledDownloadTarget"/>): the worker
        /// will not download into them again — it fell back to software decoding, or found its
        /// platform cannot transfer into a caller's buffer — and at 4K P010 they are ~100 MB a
        /// queue. Only the queue's own reference goes: a committed frame still holding the
        /// picture keeps it alive until released, so this is safe while frames are queued or
        /// being presented. Decode thread (the only one that touches the buffers); a slot it has
        /// reserved must not be using its buffer any more.
        /// </summary>
        public void ReleaseDownloadBuffers()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Pool != null)
                    ffmpeg.av_frame_unref(_slots[i].Pool);
            }
        }

        public void Commit(int slot, int serial, long ptsTicks, bool eof)
        {
            lock (_sync)
            {
                ref var s = ref _slots[slot];
                s.Serial = serial;
                s.PtsTicks = ptsTicks;
                s.Eof = eof;
                s.Sequence = _nextSequence++;
                s.State = SlotState.Ready;
                Monitor.PulseAll(_sync);
            }
        }

        /// <summary>Aborts a reservation without committing (frame unref'd, slot freed).</summary>
        public void CancelReserve(int slot)
        {
            lock (_sync)
            {
                ffmpeg.av_frame_unref(_slots[slot].Frame);
                _slots[slot].State = SlotState.Free;
                Monitor.PulseAll(_sync);
            }
        }

        /// <summary>
        /// Blocks until a committed frame exists (FIFO by commit order) or timeout. Returns the
        /// slot index or -1 (stopped / timed out). Does not consume — call <see cref="Release"/>.
        /// The slot is marked Reading so a concurrent <see cref="Flush"/> cannot free it while
        /// the present thread holds it; re-peeking returns the same held slot (it stays oldest).
        /// </summary>
        public int PeekWait(int timeoutMs, out int serial, out long ptsTicks, out bool eof)
        {
            lock (_sync)
            {
                while (true)
                {
                    if (_stopped)
                        break;

                    int best = -1;
                    long bestSeq = long.MaxValue;
                    for (int i = 0; i < _slots.Length; i++)
                    {
                        if ((_slots[i].State == SlotState.Ready || _slots[i].State == SlotState.Reading)
                            && _slots[i].Sequence < bestSeq)
                        {
                            bestSeq = _slots[i].Sequence;
                            best = i;
                        }
                    }

                    if (best >= 0)
                    {
                        _slots[best].State = SlotState.Reading;
                        serial = _slots[best].Serial;
                        ptsTicks = _slots[best].PtsTicks;
                        eof = _slots[best].Eof;
                        return best;
                    }

                    if (timeoutMs == 0 || !Monitor.Wait(_sync, timeoutMs < 0 ? Timeout.Infinite : timeoutMs))
                        break;
                }

                serial = 0;
                ptsTicks = 0;
                eof = false;
                return -1;
            }
        }

        /// <summary>
        /// Whether a newer frame waits behind the peeked <paramref name="slot"/>: committed (not
        /// mid-write), of the same serial (a pre-seek frame is not newer content, and a post-seek
        /// one is the seek's business), and a real frame rather than the EOF marker. When one does,
        /// <paramref name="ptsTicks"/> is the pts of the oldest such frame — the one that would be
        /// presented next. The present thread asks this before dropping a late frame: only a
        /// frame with a successor may be dropped, so the newest decoded picture always reaches the
        /// screen however far behind decoding falls (GitHub #187).
        /// </summary>
        public bool HasNewerReady(int slot, out long ptsTicks)
        {
            lock (_sync)
            {
                ref var held = ref _slots[slot];
                int best = -1;
                long bestSeq = long.MaxValue;
                for (int i = 0; i < _slots.Length; i++)
                {
                    ref var s = ref _slots[i];
                    if (i != slot && s.State == SlotState.Ready && !s.Eof && s.Serial == held.Serial
                        && s.Sequence > held.Sequence && s.Sequence < bestSeq)
                    {
                        bestSeq = s.Sequence;
                        best = i;
                    }
                }

                ptsTicks = best >= 0 ? _slots[best].PtsTicks : 0;
                return best >= 0;
            }
        }

        /// <summary>Frees a peeked slot (unrefs the frame data — for a downloaded hardware frame,
        /// only the slot's reference: the download buffer itself stays for the next frame).</summary>
        public void Release(int slot)
        {
            lock (_sync)
            {
                ffmpeg.av_frame_unref(_slots[slot].Frame);
                _slots[slot].State = SlotState.Free;
                Monitor.PulseAll(_sync);
            }
        }

        /// <summary>Discards all committed frames (seek). Slots mid-write are left to the decode
        /// thread; their stale serial gets them discarded by the present thread on commit. A slot
        /// the present thread holds (Reading) is left alone — its serial check + Release discard
        /// it, and unref'ing it here would free buffers sws_scale may be reading.</summary>
        public void Flush() => FlushExcept(int.MinValue);

        /// <summary><see cref="Flush"/>, keeping the committed frames of <paramref name="serial"/>:
        /// those are already post-seek, decoded by a thread that adopted the new serial before the
        /// flush got here.</summary>
        public void FlushExcept(int serial)
        {
            lock (_sync)
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].State == SlotState.Ready && _slots[i].Serial != serial)
                    {
                        ffmpeg.av_frame_unref(_slots[i].Frame);
                        _slots[i].State = SlotState.Free;
                    }
                }

                Monitor.PulseAll(_sync);
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                _stopped = true;
                Monitor.PulseAll(_sync);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _stopped = true;

                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].Frame != null)
                    {
                        var f = _slots[i].Frame;
                        ffmpeg.av_frame_free(&f);
                        _slots[i].Frame = null;
                        _slots[i].State = SlotState.Free;
                    }

                    if (_slots[i].Pool != null)
                    {
                        var f = _slots[i].Pool;
                        ffmpeg.av_frame_free(&f);
                        _slots[i].Pool = null;
                    }
                }

                Monitor.PulseAll(_sync);
            }
        }
    }
}
