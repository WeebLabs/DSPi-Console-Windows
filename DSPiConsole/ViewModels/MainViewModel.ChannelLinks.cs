using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DSPiConsole.Core.Models;
using DSPiConsole.Usb;
using DSPiConsole.Usb.Protocol;

namespace DSPiConsole.ViewModels;

/// <summary>
/// Channel links. The device moves the partners of a linked channel itself, so
/// the app writes only the channel the user touched and shows the partners at
/// once with the same rule (<see cref="ChannelLinkTable.Resolve"/>). What the
/// device then reports about them confirms it. Channel numbers here are the
/// device's own, inputs first, unless a parameter is called channelId.
/// </summary>
public partial class MainViewModel
{
    private const float LinkGainMin = -60f, LinkTrimMax = 24f, LinkGainMax = 12f;
    /// <summary>The device resolves a linked delay against its line at 48 kHz.</summary>
    private float LinkDelayMax => Platform == "RP2350" ? 42f : 21f;

    public ChannelLinkTable ChannelLinks { get; private set; } = ChannelLinkTable.Empty;

    /// <summary>The links changed, here or on the device. UI thread.</summary>
    public event Action? ChannelLinksChanged;

    public bool ChannelLinksSupported => Has(VC.LINK.ENTRY);

    // ── Channels ──

    public int LinkChannel(int channelId) => ChannelMap.AppToWire(channelId, _device.NumInputChannels);
    private int LinkAppId(int channel) => ChannelMap.WireToApp(channel, _device.NumInputChannels);
    public bool IsLinkInput(int channel) => channel < _device.NumInputChannels;

    public string LinkChannelName(int channel) =>
        LinkAppId(channel) is >= 0 and var id ? GetChannelName(Channel.FromId((ChannelId)id)) : $"Channel {channel + 1}";

    public string LinkChannelList(ushort channels) => string.Join(", ", CsChannelLayout.List(channels).Select(LinkChannelName));

    /// <summary>The link's own name, or its channels when the user gave none.</summary>
    public string LinkTitle(ChannelLink link) => link.Name.Length == 0 ? LinkChannelList(link.Channels) : link.Name;

    /// <summary>Channels a link may offer: the live inputs or the enabled outputs, whichever
    /// side <paramref name="channel"/> is on, plus anything already in the link.</summary>
    public List<int> LinkableChannels(int channel, ushort including = 0)
    {
        int inputs = _device.NumInputChannels;
        bool input = IsLinkInput(channel);
        int live = ActiveInputs.Count;
        return Enumerable.Range(input ? 0 : inputs, input ? inputs : ActiveOutputs.Count)
            .Where(c => c == channel || (including & CsChannelLayout.Bit(c)) != 0
                        || (input ? c < live : IsOutputEnabled(c - inputs))).ToList();
    }

    /// <summary>The other half of a channel's stereo pair, when it can be linked.</summary>
    public int? StereoPartner(int channel)
    {
        int first = IsLinkInput(channel) ? 0 : _device.NumInputChannels;
        int partner = first + ((channel - first) ^ 1);
        return LinkableChannels(channel).Contains(partner) ? partner : null;
    }

    /// <summary>Live channels linked with a channel in any way, by app id.</summary>
    public List<int> LinkedChannelIds(int channelId)
    {
        int channel = LinkChannel(channelId);
        ushort partners = ChannelLinks.PartnersOf(channel);
        return partners == 0 ? new() : LinkableChannels(channel)
            .Where(c => (partners & CsChannelLayout.Bit(c)) != 0).Select(LinkAppId).Where(id => id >= 0).ToList();
    }

    /// <summary>Every channel a write of <paramref name="setting"/> to a channel reaches,
    /// by app id, itself first.</summary>
    public List<int> LinkMemberIds(int channelId, CsLinkSettings setting, int band = 0)
    {
        var ids = new List<int> { channelId };
        ids.AddRange(CsChannelLayout.List(ChannelLinks.Members(LinkChannel(channelId), setting, band))
            .Select(LinkAppId).Where(id => id >= 0 && id != channelId));
        return ids;
    }

    // ── Values ──

    private float LinkGain(int channel) => IsLinkInput(channel) ? InputPreampAt(channel)
        : _channelGains.TryGetValue(LinkAppId(channel), out var db) ? db : 0f;

    private float LinkDelay(int channel) => _channelDelays.TryGetValue(LinkAppId(channel), out var ms) ? ms : 0f;

    private bool LinkMuted(int channel) => _channelMutes.TryGetValue(LinkAppId(channel), out var muted) && muted;

    private void ShowLinkGain(int channel, float db)
    {
        if (!IsLinkInput(channel))
        {
            _channelGains[LinkAppId(channel)] = db;
            MatrixOutputGainChanged?.Invoke(channel - _device.NumInputChannels);
        }
        else if (channel == 0) ApplyFromDevice(() => InputPreampLDb = db);
        else if (channel == 1) ApplyFromDevice(() => InputPreampRDb = db);
        else if (channel < 8)
        {
            _inputPreampExtDb[channel - 2] = db;
            // Even unchanged: a slider dragged past what the link allows goes back.
            InputPreampExtChanged?.Invoke(channel);
        }
    }

    private void ShowLinkDelay(int channel, float ms)
    {
        _channelDelays[LinkAppId(channel)] = ms;
        MatrixOutputDelayChanged?.Invoke(channel - _device.NumInputChannels);
    }

    private void ShowLinkMute(int channel, bool muted)
    {
        int output = channel - _device.NumInputChannels;
        // Cached twice: by channel id for the main window, by output for the matrix window.
        _channelMutes[LinkAppId(channel)] = muted;
        if (output < _outputMuted.Length) _outputMuted[output] = muted;
        MatrixOutputMuteChanged?.Invoke(output);
    }

    /// <summary>The settings a link should hold identical but does not, as a loaded preset
    /// can leave it. Never reported during a drag, when only the device is up to date.</summary>
    public CsLinkSettings LinkMismatch(ChannelLink link)
    {
        CsLinkSettings differs = 0;
        if (!link.IsActive || LinkDragging) return differs;
        var list = link.List;
        int first = list[0];
        foreach (int c in list.Skip(1))
        {
            if (link.Settings.HasFlag(CsLinkSettings.Eq) && !BandsAgree(_channelData, first, c, b => link.Shares(CsLinkSettings.Eq, b)))
                differs |= CsLinkSettings.Eq;
            if (link.Settings.HasFlag(CsLinkSettings.Crossover) && !BandsAgree(_xoverData, first, c, _ => true))
                differs |= CsLinkSettings.Crossover;
            if (link.Identical.HasFlag(CsLinkSettings.Gain) && Math.Abs(LinkGain(first) - LinkGain(c)) > 0.05f)
                differs |= CsLinkSettings.Gain;
            if (IsLinkInput(first)) continue;
            if (link.Settings.HasFlag(CsLinkSettings.Mute) && LinkMuted(first) != LinkMuted(c))
                differs |= CsLinkSettings.Mute;
            if (link.Identical.HasFlag(CsLinkSettings.Delay) && Math.Abs(LinkDelay(first) - LinkDelay(c)) > 0.005f)
                differs |= CsLinkSettings.Delay;
        }
        return differs;
    }

    private bool BandsAgree(Dictionary<int, ObservableCollection<FilterParams>> model, int a, int b, Func<int, bool> shared) =>
        !model.TryGetValue(LinkAppId(a), out var x) || !model.TryGetValue(LinkAppId(b), out var y)
        || Enumerable.Range(0, Math.Min(x.Count, y.Count)).All(i => !shared(i) || x[i].Equals(y[i]));

    // ── Changing links ──

    private readonly object _linkQueueLock = new();
    private Task _linkQueue = Task.CompletedTask;

    /// <summary>Stores <paramref name="table"/> on the device, freeing settings before
    /// anything claims them. <paramref name="match"/> then copies that channel's shared
    /// settings to the rest of its link. UI thread; the writes follow on their own queue,
    /// and the task tells whether the device took them all. <paramref name="whole"/> sends
    /// every record: in the middle of an import or restore a read from before the last
    /// write can still arrive, so the table shown here may not be the device's.</summary>
    public Task<bool> SetChannelLinks(ChannelLinkTable table, (int Index, int From)? match = null, bool whole = false)
    {
        var old = ChannelLinks;
        if (table == old && match == null && !whole) return Task.FromResult(true);
        ChannelLinks = table;
        if (match is { } m) CopyLinkedSettings(table[m.Index], m.From);
        ChannelLinksChanged?.Invoke();
        if (match != null) FiltersChanged?.Invoke(this, EventArgs.Empty);

        var writes = whole ? ChannelLinkTable.AllWrites(table) : ChannelLinkTable.Writes(old, table);
        ulong generation = _device.Generation;
        lock (_linkQueueLock)
        {
            var stored = _linkQueue.ContinueWith(_ =>
            {
                try
                {
                    // Edits still on their way belong to the links as they were.
                    SendPendingEdits();
                    SpinWait.SpinUntil(() => BandWritesIdle, 1000);
                    bool ok = true;
                    foreach (var (index, link) in writes)
                    {
                        if (_device.Generation != generation) return false;
                        if (!(ok = _device.SetChannelLink(index, link))) break;
                    }
                    if (ok && match is { } from) ok = _device.MatchChannelLink(from.Index, from.From);
                    // Show what the device holds rather than what it refused.
                    if (!ok && _device.Generation == generation) ScheduleRefusalResync();
                    return ok;
                }
                catch { return false; }
            }, TaskScheduler.Default);
            _linkQueue = stored;
            return stored;
        }
    }

    /// <summary>Completes once every link write so far has been answered.</summary>
    public Task LinkWritesAsync()
    {
        lock (_linkQueueLock) return _linkQueue;
    }

    /// <summary>What LINK.MATCH does on the device, shown at once.</summary>
    private void CopyLinkedSettings(ChannelLink link, int source)
    {
        foreach (int c in link.List.Where(c => c != source))
        {
            if (link.Settings.HasFlag(CsLinkSettings.Eq)) CopyBands(_channelData, b => link.Shares(CsLinkSettings.Eq, b));
            if (link.Settings.HasFlag(CsLinkSettings.Crossover)) CopyBands(_xoverData, _ => true);
            if (link.Identical.HasFlag(CsLinkSettings.Gain)) ShowLinkGain(c, LinkGain(source));
            if (!IsLinkInput(c))
            {
                if (link.Settings.HasFlag(CsLinkSettings.Mute)) ShowLinkMute(c, LinkMuted(source));
                if (link.Identical.HasFlag(CsLinkSettings.Delay)) ShowLinkDelay(c, LinkDelay(source));
            }

            void CopyBands(Dictionary<int, ObservableCollection<FilterParams>> model, Func<int, bool> shared)
            {
                if (!model.TryGetValue(LinkAppId(source), out var from) || !model.TryGetValue(LinkAppId(c), out var to)) return;
                for (int b = 0; b < Math.Min(from.Count, to.Count); b++)
                    if (shared(b)) to[b] = from[b].Clone();
            }
        }
        RaiseLinkedValues();
    }

    private void RaiseLinkedValues()
    {
        OnPropertyChanged(nameof(ChannelGains));
        OnPropertyChanged(nameof(ChannelDelays));
        OnPropertyChanged(nameof(ChannelMutes));
    }

    // ── Drags ──

    private long _linkDragUntil;
    private bool _linkDragSolo;

    /// <summary>The device is ahead of the model: it follows a drag live, the model takes
    /// it on release.</summary>
    private bool LinkDragging => Environment.TickCount64 < _linkDragUntil;

    /// <summary>A gain, trim or delay slider was grabbed. <paramref name="solo"/> (Alt held)
    /// moves this channel alone and so sets a new difference.</summary>
    public void BeginLinkDrag(bool solo)
    {
        _linkDragSolo = solo;
        _linkDragUntil = long.MaxValue;   // however long the slider is held still
    }

    public void EndLinkDrag()
    {
        _linkDragSolo = false;
        _linkDragUntil = 0;
    }

    /// <summary>A drag not held by a slider is over: a value was committed.</summary>
    private void EndUnheldLinkDrag()
    {
        if (_linkDragUntil != long.MaxValue) _linkDragUntil = 0;
    }

    /// <summary>Marks a local drag; it ends at the commit, or by itself if none comes.</summary>
    private void NoteLinkDrag() => _linkDragUntil = Math.Max(_linkDragUntil, Environment.TickCount64 + 5000);

    /// <summary>This write should leave the channel's link behind. Where the link holds the
    /// setting identical there is no difference to set.</summary>
    private bool MovesAlone(int channel, CsLinkSettings setting) =>
        _linkDragSolo && KeepsDifferences(channel, setting);

    private bool KeepsDifferences(int channel, CsLinkSettings setting) =>
        ChannelLinks.LinkFor(setting, channel) is { } link && (link.Keep & setting) != 0;

    // ── Writing a linked value ──

    private void SendGain(int channel, float db, bool alone)
    {
        if (alone) DeviceWrite(() => _device.SetChannelGainAlone(channel, db));
        else if (IsLinkInput(channel)) DeviceWrite(() => _device.SetInputPreamp(channel, db));
        else { int output = channel - _device.NumInputChannels; DeviceWrite(() => _device.SetOutputGain(output, db)); }
    }

    /// <summary>Sets a trim or gain and moves its partners with it. <paramref name="was"/> is
    /// the channel's value before, which a property setter has already replaced.</summary>
    private void WriteLinkedGain(int channel, float db, float was, bool? alone = null)
    {
        bool solo = alone ?? MovesAlone(channel, CsLinkSettings.Gain);
        var moved = solo ? new() { [channel] = db }
            : ChannelLinks.Resolve(channel, CsLinkSettings.Gain, db, LinkGainMin, IsLinkInput(channel) ? LinkTrimMax : LinkGainMax,
                c => c == channel ? was : LinkGain(c));
        foreach (var (c, value) in moved)
        {
            ShowLinkGain(c, value);
            _heldLinkChanges.Remove(GainOffset(c));   // from during the drag
        }
        SendGain(channel, db, solo);
        EndUnheldLinkDrag();
    }

    /// <summary>Sets one input's trim, leaving its partners where they are if their link
    /// keeps differences. For writing several channels whose values are all given.</summary>
    public void SetInputPreampAlone(int channel, float db)
    {
        db = MathF.Round(db, 1);
        if (Math.Abs(InputPreampAt(channel) - db) < 0.05f) return;
        WriteLinkedGain(channel, db, InputPreampAt(channel), KeepsDifferences(channel, CsLinkSettings.Gain));
    }

    /// <summary>The same for an output's gain.</summary>
    public void SetOutputGainAlone(int channelId, float db)
    {
        if (GetOutputIndex(channelId) < 0) return;
        int channel = LinkChannel(channelId);
        db = MathF.Round(db, 1);
        if (Math.Abs(LinkGain(channel) - db) < 0.005f) return;
        WriteLinkedGain(channel, db, LinkGain(channel), KeepsDifferences(channel, CsLinkSettings.Gain));
        OnPropertyChanged(nameof(ChannelGains));
    }

    private void WriteLinkedDelay(int channel, float ms)
    {
        bool solo = MovesAlone(channel, CsLinkSettings.Delay);
        var moved = solo ? new() { [channel] = ms }
            : ChannelLinks.Resolve(channel, CsLinkSettings.Delay, ms, 0f, LinkDelayMax, LinkDelay);
        int inputs = _device.NumInputChannels;
        foreach (var (c, value) in moved)
        {
            ShowLinkDelay(c, value);
            _heldLinkChanges.Remove(BulkParamsParser.OffsetOutputs + (c - inputs) * 12 + 8);
            _heldLinkChanges.Remove(BulkParamsParser.OffsetDelays + c * 4);
        }
        SendDelay(channel - inputs, ms, solo);
        EndUnheldLinkDrag();
    }

    private void SendDelay(int output, float ms, bool alone) =>
        DeviceWrite(() => { if (alone) _device.SetOutputDelayAlone(output, ms); else _device.SetOutputDelay(output, ms); });

    private int GainOffset(int channel) => IsLinkInput(channel)
        ? BulkParamsParser.OffsetPreamp + channel * 4
        : BulkParamsParser.OffsetOutputs + (channel - _device.NumInputChannels) * 12 + 4;

    // ── Bands ──

    private static bool IsXoverBand(int wireBand) => wireBand >= CrossoverFilter.XoverBandBase;

    /// <summary>Every channel a write of this band reaches, itself first. Crossover bands
    /// follow their own setting.</summary>
    private List<int> BandMemberIds(int channelId, int wireBand) =>
        LinkMemberIds(channelId, IsXoverBand(wireBand) ? CsLinkSettings.Crossover : CsLinkSettings.Eq, IsXoverBand(wireBand) ? 0 : wireBand);

    /// <summary>Changes a band in the model on a channel and on its partners, each with a
    /// copy of its own, and drops what older writes of it left waiting.</summary>
    private void ChangeModelBand(int channelId, int wireBand, Func<FilterParams, FilterParams> change, bool cancelDeferred = true)
    {
        bool xover = IsXoverBand(wireBand);
        int index = xover ? wireBand - CrossoverFilter.XoverBandBase : wireBand;
        foreach (int id in BandMemberIds(channelId, wireBand))
        {
            if (cancelDeferred) CancelDeferredFilterSend(id, wireBand);
            if ((xover ? _xoverData : _channelData).TryGetValue(id, out var bands) && index < bands.Count)
                bands[index] = change(bands[index]);
            _heldLinkChanges.Remove(BandOffset(id, wireBand));
        }
    }

    private int BandOffset(int channelId, int wireBand)
    {
        int channel = LinkChannel(channelId);
        return IsXoverBand(wireBand)
            ? DspDevice.CrossoverWireOffset + ((channel - _device.NumInputChannels) * CrossoverFilter.MaxXoverBands
                + wireBand - CrossoverFilter.XoverBandBase) * BulkParamsParser.WireBandSize
            : BulkParamsParser.OffsetEq + (channel * BulkParamsParser.WireMaxBands + wireBand) * BulkParamsParser.WireBandSize;
    }

    private int _bandWrites;

    /// <summary>A band write on its own task, one at a time, counted so a change of links
    /// can wait for it.</summary>
    private Task<T> BandWriteAsync<T>(Func<T> write)
    {
        Interlocked.Increment(ref _bandWrites);
        return Task.Run(() =>
        {
            try { lock (_filterWriteGate) return write(); }
            finally { Interlocked.Decrement(ref _bandWrites); }
        });
    }

    private bool BandWritesIdle
    {
        get
        {
            if (Volatile.Read(ref _bandWrites) > 0) return false;
            lock (_liveSendLock) return _livePending.Count == 0;
        }
    }

    /// <summary>An edit of this band, on any channel of its link, has not gone out yet.</summary>
    private bool BandSendPending(int channelId, int wireBand)
    {
        foreach (int id in BandMemberIds(channelId, wireBand))
        {
            lock (_filterDebounceCts) if (_filterDebounceCts.ContainsKey((id, wireBand))) return true;
            lock (_liveSendLock) if (_livePending.ContainsKey((id, wireBand))) return true;
        }
        return false;
    }

    // ── Changes the device made ──

    private readonly Dictionary<int, Action> _heldLinkChanges = new();
    private bool _linkFlushScheduled;

    /// <summary>Partner changes arrive per channel and per drag step. They are gathered for a
    /// tenth of a second and until a local drag ends, because a drag works out its
    /// partners from the values it started with. UI thread.</summary>
    private void HoldLinkedChange(int offset, Action apply)
    {
        _heldLinkChanges[offset] = apply;
        ScheduleHeldLinkChanges();
    }

    private void ScheduleHeldLinkChanges()
    {
        if (_linkFlushScheduled) return;
        _linkFlushScheduled = true;
        Task.Delay(100).ContinueWith(_ => _dispatcher.TryEnqueue(() =>
        {
            _linkFlushScheduled = false;
            if (_heldLinkChanges.Count == 0) return;
            // A band write on its way brings a report of its own, which drops an older one here.
            if (LinkDragging || Volatile.Read(ref _bandWrites) > 0) { ScheduleHeldLinkChanges(); return; }
            var ready = _heldLinkChanges.Values.ToList();
            _heldLinkChanges.Clear();
            _filtersChangedByDevice = false;
            foreach (var apply in ready) apply();
            if (_filtersChangedByDevice) FiltersChanged?.Invoke(this, EventArgs.Empty);
        }), TaskScheduler.Default);
    }

    /// <summary>A held band changed the model; the graph is redrawn once for all of them.</summary>
    private bool _filtersChangedByDevice;

    /// <summary>A band the device reported, for the model.</summary>
    private void TakeNotifiedBand(BandParamNotification n, bool xover)
    {
        if (n.Source != ParamSource.Internal)
        {
            if (Apply()) FiltersChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        int wireBand = xover ? CrossoverFilter.XoverBandBase + n.Band : n.Band;
        HoldLinkedChange(BandOffset(n.Channel, wireBand), () =>
        {
            // An edit still on its way brings a newer report of its own.
            if (!BandSendPending(n.Channel, wireBand)) _filtersChangedByDevice |= Apply();
        });

        bool Apply()
        {
            // A value the model already holds changes nothing; skip the rebuild
            // of the graph and the band list it would trigger.
            if (!(xover ? _xoverData : _channelData).TryGetValue(n.Channel, out var bands)
                || n.Band >= bands.Count || bands[n.Band].Equals(n.Params)) return false;
            bands[n.Band] = n.Params;
            return true;
        }
    }

    /// <summary>Trims, output gains, mutes and delays.</summary>
    private static bool IsLinkableValue(int offset) =>
        offset >= BulkParamsParser.OffsetPreamp && offset < BulkParamsParser.OffsetEq
        || offset >= BulkParamsParser.OffsetOutputs && offset < BulkParamsParser.OffsetPreamp;

    private void HookChannelLinks()
    {
        _device.BandParamNotified += (_, n) =>
        {
            if (!_device.IsOwnWrite(n.Origin)) _dispatcher.TryEnqueue(() => TakeNotifiedBand(n, xover: false));
        };
        // n.Band is the crossover band's own number (0..3).
        _device.XoverBandParamNotified += (_, n) =>
        {
            if (!_device.IsOwnWrite(n.Origin)) _dispatcher.TryEnqueue(() => TakeNotifiedBand(n, xover: true));
        };
        // Reports held so far are older than our own write, so showing them later
        // would undo what the user just set.
        _device.OwnWriteEchoed += (offset, size) =>
        {
            if (offset < BulkParamsParser.OffsetOutputs || offset >= BulkParamsParser.OffsetChannelNames) return;
            _dispatcher.TryEnqueue(() =>
            {
                foreach (int held in _heldLinkChanges.Keys.Where(k => k >= offset && k < offset + size).ToList())
                    _heldLinkChanges.Remove(held);
            });
        };
    }

    /// <summary>One link the device reported.</summary>
    private void ApplyNotifiedLink(int offset, byte[] payload)
    {
        if (offset % ChannelLink.Size != 0 || ChannelLink.Decode(payload) is not { } link) return;
        var table = ChannelLinks.With(offset / ChannelLink.Size, link);
        if (table == ChannelLinks) return;
        ChannelLinks = table;
        ChannelLinksChanged?.Invoke();
    }

    /// <summary>UI thread, once the rest of the bulk image is in the model.</summary>
    private void SeedChannelLinksFromBulk(BulkParams bp)
    {
        _heldLinkChanges.Clear();
        var table = ChannelLinkTable.Decode(bp.Links);
        if (table != ChannelLinks)
        {
            ChannelLinks = table;
            ChannelLinksChanged?.Invoke();
        }
        // After the rest of this seed, which it compares.
        if (!DeviceFlowRunning) _dispatcher.TryEnqueue(AdoptStoredPairLinks);
    }

    // ── One band ──

    /// <summary>Whether this channel's link shares <paramref name="band"/>, or null when its
    /// link has no EQ to offer.</summary>
    public bool? BandLinkState(int channelId, int band)
    {
        int channel = LinkChannel(channelId);
        if (ChannelLinks.LinkFor(CsLinkSettings.Eq, channel, band) != null) return true;
        return ChannelLinks.Holding(channel).Any(i => ChannelLinks[i].Settings.HasFlag(CsLinkSettings.Eq)) ? false : null;
    }

    public void UnlinkBand(int channelId, int band)
    {
        int channel = LinkChannel(channelId);
        foreach (int i in ChannelLinks.Holding(channel))
            if (ChannelLinks[i].Shares(CsLinkSettings.Eq, band))
            {
                SetChannelLinks(ChannelLinks.Placing(ChannelLinks[i].WithBand(band, false), i));
                return;
            }
    }

    /// <summary>What sharing one more band involves: the link after it, whether the channels'
    /// bands differ, and the links that would give the band up.</summary>
    public sealed record BandLinkPlan(ChannelLinkTable Table, int Index, int From, bool Differs,
        CsLinkSettings OtherDifferences, IReadOnlyList<string> Owners);

    public BandLinkPlan? PlanBandLink(int channelId, int band)
    {
        int channel = LinkChannel(channelId);
        foreach (int i in ChannelLinks.Holding(channel))
        {
            if (!ChannelLinks[i].Settings.HasFlag(CsLinkSettings.Eq)) continue;
            var link = ChannelLinks[i].WithBand(band, true);
            bool differs = link.List.Any(c => !BandsAgree(_channelData, channel, c, b => b == band));
            var owners = ChannelLinks.Conflicts(link, i).Links.Select(o => LinkTitle(ChannelLinks[o])).ToList();
            return new(ChannelLinks.Placing(link, i), i, channel, differs, LinkMismatch(ChannelLinks[i]), owners);
        }
        return null;
    }

    // ── Upgrade ──

    /// <summary>The connection the stored pair links were last offered to. One try each:
    /// a refused write reads everything back, which comes here again.</summary>
    private ulong? _pairLinksOffered;

    /// <summary>Input pairs used to be linked by this app and remembered per device. Moves
    /// that choice into the current preset once, and forgets it when the device has it.</summary>
    private async void AdoptStoredPairLinks()
    {
        var settings = Models.AppSettings.Instance;
        if (!ChannelLinksSupported || DeviceFlowRunning || _device.SelectedDeviceInfo?.Serial is not { Length: > 0 } serial
            || _pairLinksOffered == _device.Generation) return;
        _pairLinksOffered = _device.Generation;
        bool own = settings.LinkedInputPairsBySerial.TryGetValue(serial, out int mask);
        if (!own)
        {
            // Older still: one choice for whatever device was connected.
            mask = (settings.MasterPeqLinked ? 1 : 0)
                 | (settings.InputPairLinkedExt ?? []).Take(3).Select((on, i) => on ? 2 << i : 0).Sum();
            if (mask == 0) return;
        }
        if (!await SetChannelLinks(ChannelLinks.Adopting(mask, _device.NumInputChannels, link => LinkMismatch(link) == 0))) return;
        if (own) settings.LinkedInputPairsBySerial.Remove(serial);
        else (settings.MasterPeqLinked, settings.InputPairLinkedExt) = (false, new bool[3]);
        settings.Save();
    }
}
