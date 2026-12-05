using System.Security.Cryptography;
using System.Text;

namespace FolderLens;

internal sealed record DiagnosticOffer(string ContextHash, string[] Attachments, string Text, int Utf8Bytes);

// Only holds one sanitized, reviewed payload. No discovery, file/registry access,
// configuration secrets, networking, or ability to execute a diagnostic action.
internal sealed class DiagnosticContextAuthority(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private object? _pending;
    private Receipt? _offered;

    private sealed record Receipt(string Hash, string Revision, long ViewEpoch, long IssuedAt,
        DiagnosticAttachment Attachment);

    internal object Begin()
    {
        lock (_gate)
        {
            _offered = null;
            return _pending = new();
        }
    }

    internal DiagnosticOffer Publish(object pending, string revision, long viewEpoch, DiagnosticAttachment attachment)
    {
        int count = Encoding.UTF8.GetByteCount(attachment.Text);
        if (count is 0 or > 8192 || attachment.Modules.Length is 0 or > 5)
            throw new InvalidOperationException("诊断摘要为空或超出发送上限。");
        // The random salt prevents a later approval of identical preview text from
        // revalidating a stale token. The bytes actually retained are immutable.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(RandomNumberGenerator.GetBytes(32));
        digest.AppendData(Encoding.UTF8.GetBytes(attachment.Text));
        string hash = Convert.ToHexStringLower(digest.GetHashAndReset());
        lock (_gate)
        {
            if (!ReferenceEquals(_pending, pending))
                throw new OperationCanceledException("摘要选择已变化。");
            _pending = null;
            _offered = new(hash, revision, viewEpoch, _clock.GetTimestamp(), attachment with { Modules = [.. attachment.Modules] });
            return new(hash, [.. attachment.Modules], attachment.Text, count);
        }
    }

    internal DiagnosticAttachment? Consume(string revision, long viewEpoch, string[] modules, string hash)
    {
        lock (_gate)
        {
            if (_offered is not { } offered || offered.Hash != hash) return null;
            _offered = null;
            return offered.Revision == revision && offered.ViewEpoch == viewEpoch &&
                _clock.GetElapsedTime(offered.IssuedAt) < TimeSpan.FromMinutes(5) &&
                offered.Attachment.Modules.SequenceEqual(modules, StringComparer.Ordinal) ? offered.Attachment : null;
        }
    }

    internal void Revoke(string hash)
    {
        lock (_gate)
            if (_offered?.Hash == hash) _offered = null;
    }

    internal void Discard()
    {
        lock (_gate)
        {
            _pending = null;
            _offered = null;
        }
    }
}
