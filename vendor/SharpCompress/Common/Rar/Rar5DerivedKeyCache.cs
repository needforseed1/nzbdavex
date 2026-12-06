using System;
using System.Security.Cryptography;
using System.Threading;
using System.Collections.Generic;

namespace SharpCompress.Common.Rar;

// RAR5 archive headers share password, salt, and KDF count while each header
// supplies its own IV. Keep one derivation for an archive walk and continue to
// create a fresh AES transform per header. The lock also coalesces derivation
// if a canceled caller lets shared resolution work briefly overlap its retry.
internal sealed class Rar5DerivedKeyCache(bool deferPswCheck = false) : IDisposable
{
    private readonly object _gate = new();
    private readonly List<List<byte[]>> _ownedKeys = new();
    private bool _disposed;
    private string? _password;
    private byte[]? _salt;
    private int _lg2Count;
    private List<byte[]>? _derivedKey;

    internal bool DeferPswCheck { get; } = deferPswCheck;

    internal int DerivationCount { get; private set; }

    internal List<byte[]> GetOrCreate(
        string password,
        byte[] salt,
        int lg2Count,
        Func<List<byte[]>> derive,
        CancellationToken cancellationToken = default
    )
    {
        // A speculative caller must also be cancellable while another reader
        // holds the derivation lock.
        while (!Monitor.TryEnter(_gate, 25)) cancellationToken.ThrowIfCancellationRequested();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (
                _derivedKey is not null
                && string.Equals(_password, password, StringComparison.Ordinal)
                && _lg2Count == lg2Count
                && _salt.AsSpan().SequenceEqual(salt)
            )
            {
                return _derivedKey;
            }

            DerivationCount++;
            var material = derive();
            if (cancellationToken.IsCancellationRequested)
            {
                Clear(material);
                cancellationToken.ThrowIfCancellationRequested();
            }
            // Publish identity and material together only after successful derivation.
            // A failed/cancelled attempt must leave the previous cache identity intact.
            _ownedKeys.Add(material);
            _password = password;
            _salt = (byte[])salt.Clone();
            _lg2Count = lg2Count;
            _derivedKey = material;
            return _derivedKey;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var material in _ownedKeys) Clear(material);
            _ownedKeys.Clear();
            _derivedKey = null;
            _password = null;
            if (_salt is not null) CryptographicOperations.ZeroMemory(_salt);
            _salt = null;
        }
    }

    private static void Clear(List<byte[]> material)
    {
        foreach (var bytes in material)
            if (bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
    }
}
