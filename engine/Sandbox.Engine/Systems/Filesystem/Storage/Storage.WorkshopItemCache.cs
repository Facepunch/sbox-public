using System.Diagnostics;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// Stores private item snapshots. After a write, only Steam responses newer than the change can replace the snapshot.
	/// </summary>
	internal sealed class WorkshopItemCache
	{
		readonly Dictionary<ulong, (QueryItem Item, long ChangedAt, long OldestResponse)> entries = new();

		internal QueryItem Find( ulong id, long oldest = long.MinValue )
		{
			lock ( entries )
			{
				var entry = entries.GetValueOrDefault( id );
				return entry.OldestResponse >= oldest ? entry.Item : null;
			}
		}

		internal void MarkChanged( IReadOnlyCollection<ulong> ids )
		{
			lock ( entries )
			{
				var now = Stopwatch.GetTimestamp();
				foreach ( var id in ids )
					entries[id] = (null, now, 0);
			}
		}

		// A batched ID lookup must bypass Steam's own cache if it could predate a local write.
		internal int GetCacheAge( ulong[] ids, int seconds )
		{
			if ( seconds <= 0 ) return 0;

			var oldest = OldestResponse( seconds );
			lock ( entries )
			{
				foreach ( var id in ids )
				{
					var changed = entries.GetValueOrDefault( id ).ChangedAt;
					if ( changed != 0 && changed >= oldest ) return 0;
				}
			}

			return seconds;
		}

		internal static long OldestResponse( int seconds ) => Stopwatch.GetTimestamp() - (long)Math.Max( 0, seconds ) * Stopwatch.Frequency;

		internal void Store( IReadOnlyList<QueryItem> items, long oldest )
		{
			if ( items is null ) return;

			lock ( entries )
			{
				foreach ( var item in items )
				{
					if ( item.Id is 0 or ulong.MaxValue ) continue;

					var changed = entries.GetValueOrDefault( item.Id ).ChangedAt;
					if ( changed != 0 && oldest < changed ) continue;

					// Steam returns an empty title for a deleted item.
					if ( string.IsNullOrEmpty( item.Title ) && changed == 0 )
					{
						entries.Remove( item.Id );
					}
					else
					{
						entries[item.Id] = (string.IsNullOrEmpty( item.Title ) ? null : item.Copy(), changed, oldest);
					}
				}
			}
		}
	}
}
