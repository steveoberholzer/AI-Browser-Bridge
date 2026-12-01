using System.Text.RegularExpressions;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Browser;

/// <summary>Snapshot of one cross-origin child frame, taken by the page agent running inside that frame.</summary>
internal sealed record FramePart(uint FrameId, string Url, string Text, IReadOnlyList<SnapshotElement> Elements);

/// <summary>
/// Combines the top document's snapshot with snapshots of its cross-origin child frames. Pure logic (no WebView2),
/// so it is unit tested. Frame elements get refs of the form "f{frameId}:g{gen}:e{n}" that route actions to the frame.
/// Frames whose origin the profile doesn't allow are hidden from agents (listed, but no text or elements).
/// </summary>
internal static partial class FrameSnapshots
{
    public const string OldCrossOriginLimitation = "Cross-origin frame content is not inspected or actionable.";

    [GeneratedRegex(@"^f(\d{1,10}):(g\d+:e\d+)$")]
    private static partial Regex FrameRef();

    public static string Prefix(uint frameId) => $"f{frameId}:";

    public static bool TryParseRef(string? reference, out uint frameId, out string inner)
    {
        frameId = 0; inner = reference ?? "";
        if (reference is null) return false;
        var m = FrameRef().Match(reference);
        if (!m.Success || !uint.TryParse(m.Groups[1].Value, out frameId)) return false;
        inner = m.Groups[2].Value;
        return true;
    }

    /// <summary>True when the frame's document is cross-origin to the top document (same-origin frames are already covered by the top walker).</summary>
    public static bool IsCrossOrigin(string topOrigin, string frameUrl)
    {
        if (string.IsNullOrEmpty(frameUrl) || frameUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
        var o = OriginUtil.GetOrigin(frameUrl);
        return o.Length > 0 && !string.Equals(o, topOrigin, StringComparison.OrdinalIgnoreCase);
    }

    public static TabSnapshot Merge(TabSnapshot top, IReadOnlyList<FramePart> parts, Func<string, bool>? originAllowed, int maxText)
    {
        var elements = top.Elements.ToList();
        var frames = top.Frames.ToList();
        var topFrameCount = frames.Count; // entries from the top walker come first; frame snapshots are appended after
        var text = new System.Text.StringBuilder(top.Text);
        var truncated = top.TextTruncated;
        var limitations = top.Limitations.Where(l => l != OldCrossOriginLimitation).ToList();
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in parts)
        {
            if (!IsCrossOrigin(top.Origin, part.Url)) continue;
            var origin = OriginUtil.GetOrigin(part.Url);
            var path = $"f{part.FrameId}";
            if (originAllowed is null || !originAllowed(origin))
            {
                hidden.Add(origin);
                frames.Add(new FrameInfo { Path = path, Url = Redactor.RedactUrl(part.Url) ?? "", CrossOrigin = true, Supported = false });
                continue;
            }
            inspected.Add(origin);
            frames.Add(new FrameInfo { Path = path, Url = Redactor.RedactUrl(part.Url) ?? "", CrossOrigin = true, Supported = true });
            var prefix = Prefix(part.FrameId);
            elements.AddRange(part.Elements.Select(e => e with { Ref = prefix + e.Ref, Frame = e.Frame is null ? path : path + "/" + e.Frame }));
            if (!string.IsNullOrWhiteSpace(part.Text) && !truncated)
            {
                var header = $"\n\n[frame {path}: {origin}]\n";
                var room = maxText - text.Length - header.Length;
                if (room <= 0) truncated = true;
                else
                {
                    text.Append(header).Append(part.Text.Length > room ? part.Text[..room] : part.Text);
                    if (part.Text.Length > room) truncated = true;
                }
            }
        }

        // The top walker lists cross-origin <iframe>s it could not enter; mark the ones covered by a frame snapshot.
        for (var i = 0; i < topFrameCount; i++)
        {
            var f = frames[i];
            if (f.CrossOrigin && !f.Supported && inspected.Contains(OriginUtil.GetOrigin(f.Url)))
                frames[i] = f with { Supported = true };
        }
        if (inspected.Count > 0)
            limitations.Add("Elements inside cross-origin frames have refs starting with f<id>: and are targeted like any other element.");
        foreach (var o in hidden)
            limitations.Add($"Frame content from {o} is hidden: that origin is not in the profile's allowed origins.");
        if (frames.Take(topFrameCount).Any(f => f.CrossOrigin && !f.Supported && !hidden.Contains(OriginUtil.GetOrigin(f.Url))))
            limitations.Add("Some cross-origin frames were not inspected (frames nested inside another cross-origin frame, or still loading).");

        return top with { Elements = elements, Frames = frames, Text = text.ToString(), TextTruncated = truncated, Limitations = limitations };
    }
}
