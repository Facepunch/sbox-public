using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sandbox.Network;

internal sealed class JoinTableIndex
{
	readonly Dictionary<Sha256Digest, int> slots;
	readonly int[] nextDuplicate;

	JoinTableIndex( ReadOnlySpan<Sha256Digest> digests )
	{
		slots = new( digests.Length );

		for ( int slot = 0; slot < digests.Length; slot++ )
		{
			var digest = digests[slot];

			if ( slots.TryAdd( digest, slot ) )
				continue;

			nextDuplicate ??= new int[digests.Length];
			nextDuplicate[slot] = slots[digest] + 1;
			slots[digest] = slot;
		}
	}

	internal static JoinTableIndex From( byte[] manifest )
	{
		if ( manifest is not { Length: > 0 } || manifest.Length % SHA256.HashSizeInBytes != 0 )
			return null;

		if ( manifest.Length / SHA256.HashSizeInBytes > JoinTablePack.MaxEntries )
			return null;

		return new JoinTableIndex( MemoryMarshal.Cast<byte, Sha256Digest>( manifest ) );
	}

	internal bool TryTakeSlot( Sha256Digest digest, out int slot )
	{
		if ( !slots.Remove( digest, out slot ) )
			return false;

		if ( nextDuplicate is not null && nextDuplicate[slot] != 0 )
			slots.Add( digest, nextDuplicate[slot] - 1 );

		return true;
	}
}
