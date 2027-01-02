namespace Sandbox.Network;

internal sealed class JoinFileTable( string name ) : StringTable( name, true )
{
	internal override bool CachedForRejoin => true;

	protected override void WriteSnapshotEntry( Connection client, Entry entry, ref ByteStream bs )
	{
		if ( client?.JoinFiles is { } files
			&& JoinTablePack.Eligible( entry.Data.Length )
			&& files.TryTakeSlot( entry.Hash, out var slot ) )
		{
			bs.Write( ~slot );
			return;
		}

		base.WriteSnapshotEntry( client, entry, ref bs );
	}

	protected override void ReadSnapshotEntry( Connection host, string name, ref ByteStream bs )
	{
		var length = bs.Read<int>();
		if ( length < 0 )
		{
			var cache = host?.System?.JoinCache ?? throw new DisconnectException( "Unexpected cached network file reference." );
			Set( name, cache.Take( ~length ) );
			return;
		}

		if ( length > MaxEntryBytes )
			throw new IndexOutOfRangeException( $"Array length {length} exceeds maximum {MaxEntryBytes}" );

		Set( name, bs.ReadByteStream( length ).ToArray() );
	}
}
