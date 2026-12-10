using System.Diagnostics;
using System.Windows;

namespace Esgee.Interop;

/// <summary>
/// DoDragDrop plus the one log line that says how it ended: the effect, how
/// long the modal drag ran, and the window it ended over (process, title,
/// class, and an integrity-level note — UIPI silently refuses drops from a
/// normal process onto an elevated one). "Drag stopped working until I
/// rebooted" used to leave no trace at all; now every drag reads like
///   drag: shelf shot 851 -> Copy after 1840 ms (prepare 3 ms); drop on explorer "Downloads" (CabinetWClass) at 812,455
/// and /health counts the outcomes.
/// </summary>
internal static class DragOutcome
{
    /// <summary>A drag that returns None faster than this never really ran
    /// (button already up, OLE refused to start, a stuck drag elsewhere).</summary>
    private const long InstantMs = 150;

    /// <param name="what">"shelf shot 851", "archive shot 12", "archive HQ:340" —
    /// the first word is the source /health groups by.</param>
    public static DragDropEffects Run(DependencyObject source, DataObject data, string what, long prepareMs)
    {
        var sw = Stopwatch.StartNew();
        DragDropEffects effect;
        try
        {
            effect = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Log.Error($"drag: {what} -> error after {sw.ElapsedMilliseconds} ms: {ex.GetType().Name} " +
                      $"0x{ex.HResult:X8} {ex.Message}; drop on {WindowProbe.Format(WindowProbe.UnderCursor())}");
            return DragDropEffects.None;
        }
        sw.Stop();

        var target = WindowProbe.UnderCursor();
        var instant = effect == DragDropEffects.None && sw.ElapsedMilliseconds < InstantMs;
        var ownWindow = target.Pid == (uint)Environment.ProcessId;
        var line = $"drag: {what} -> {effect} after {sw.ElapsedMilliseconds} ms (prepare {prepareMs} ms); " +
                   $"drop on {WindowProbe.Format(target)}" +
                   (instant ? " — ended at once, the OLE drag never really ran" : "") +
                   (effect == DragDropEffects.None && ownWindow && !instant ? " — released over esgee itself" : "");

        // A refused drop onto another app is the "drag is broken" signal;
        // so is a drag that never started. Released over esgee (or Esc) is
        // just a change of mind, and stays INFO.
        var suspicious = effect == DragDropEffects.None &&
                         (instant || (!ownWindow && WindowProbe.IntegrityMismatch(target)));
        if (suspicious) Log.Warn(line);
        else Log.Info(line);
        return effect;
    }
}
