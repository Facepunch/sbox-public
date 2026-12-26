namespace Sandbox.Network;

internal sealed class JoinFileTable( string name ) : StringTable( name, true )
{
	sealed class FileEntry : Entry
	{
		Sha256Digest? digest;

		public override byte[] Data
		{
			get => base.Data;
			set
			{
				base.Data = value;
				digest = null;
			}
		}

		internal Sha256Digest Digest => digest ??= Sha256Digest.Of( Data );
	}

	internal override bool CachedForRejoin => true;

	protected override Entry CreateEntry() => new FileEntry();

	protected override void WriteSnapshotEntry( Connection client, Entry entry, ref ByteStream bs )
	{
		if ( client?.JoinFiles is { } files
			&& JoinTableCache.Eligible( entry.Data )
			&& files.TryTakeSlot( ((FileEntry)entry).Digest, out var slot ) )
		{
			bs.Write( ~slot );
			return;
		}

		base.WriteSnapshotEntry( client, entry, ref bs );
	}

	protected override void ReadSnapshotEntry( Connection host, string name, ref ByteStream bs )
	{
		if ( host?.System?.JoinCache is { } cache )
		{
			var start = bs.Position;
			var length = bs.Read<int>();

			if ( length < 0 )
			{
				var slot = ~length;
				var data = cache.Take( slot ) ?? throw new DisconnectException( "Invalid cached network file reference." );

				Set( name, data );
				return;
			}

			bs.Position = start;
		}

		base.ReadSnapshotEntry( host, name, ref bs );
	}
}
