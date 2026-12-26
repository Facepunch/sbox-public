using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sandbox.Network;

internal readonly record struct Sha256Digest( ulong A, ulong B, ulong C, ulong D )
{
	internal static Sha256Digest Of( byte[] bytes )
	{
		Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
		SHA256.HashData( bytes, hash );

		return MemoryMarshal.Read<Sha256Digest>( hash );
	}
}
