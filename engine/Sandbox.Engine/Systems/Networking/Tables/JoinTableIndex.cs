using System.Runtime.InteropServices;

namespace Sandbox.Network;

internal sealed class JoinTableIndex
{
	readonly Dictionary<ulong, int> slots;
	readonly int[] nextDuplicate;

	JoinTableIndex( ReadOnlySpan<ulong> hashes )
	{
		slots = new( hashes.Length );

		for ( int slot = hashes.Length - 1; slot >= 0; slot-- )
		{
			var hash = hashes[slot];
			if ( slots.TryAdd( hash, slot ) )
				continue;

			nextDuplicate ??= new int[hashes.Length];
			nextDuplicate[slot] = slots[hash];
			slots[hash] = slot;
		}
	}

	internal static JoinTableIndex From( byte[] manifest )
	{
		if ( manifest is not { Length: > 0 } || manifest.Length % sizeof( ulong ) != 0 )
			return null;

		var hashes = MemoryMarshal.Cast<byte, ulong>( manifest );
		return hashes.Length <= JoinTablePack.MaxEntries ? new JoinTableIndex( hashes ) : null;
	}

	internal bool TryTakeSlot( ulong hash, out int slot )
	{
		if ( !slots.Remove( hash, out slot ) )
			return false;

		if ( nextDuplicate?[slot] is > 0 )
			slots.Add( hash, nextDuplicate[slot] );

		return true;
	}
}
