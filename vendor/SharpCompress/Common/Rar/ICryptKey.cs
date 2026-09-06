using System.Security.Cryptography;
using System.Threading;

namespace SharpCompress.Common.Rar;

internal interface ICryptKey
{
    ICryptoTransform Transformer(byte[] salt, CancellationToken cancellationToken = default);
}
