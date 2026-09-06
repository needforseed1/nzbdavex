using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;

namespace SharpCompress.Common.Rar;

internal sealed class Rar3DerivedKeyMaterial(byte[] key, byte[] initV)
{
    internal byte[] Key { get; } = key;
    internal byte[] InitV { get; } = initV;
}

internal sealed class Rar3DerivedKeyCache : IDisposable
{
    private readonly object _gate = new();
    private readonly List<Rar3DerivedKeyMaterial> _ownedKeys = new();
    private bool _disposed;
    private string? _password;
    private byte[]? _salt;
    private Rar3DerivedKeyMaterial? _derivedKey;

    internal int DerivationCount { get; private set; }

    internal Rar3DerivedKeyMaterial GetOrCreate(
        string password,
        byte[] salt,
        Func<Rar3DerivedKeyMaterial> derive,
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

    private static void Clear(Rar3DerivedKeyMaterial material)
    {
        CryptographicOperations.ZeroMemory(material.Key);
        CryptographicOperations.ZeroMemory(material.InitV);
    }
}
