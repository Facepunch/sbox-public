using Sandbox.Engine;

namespace Sandbox.Network;

internal partial class NetworkSystem
{
	[ConVar( "net_server_download_rate", ConVarFlags.Protected, Min = 0, Help = "Combined upload rate for network assets in KiB/s. 0 = unlimited." )]
	internal static int FileUploadKiB { get; set; } = 8192;

	internal struct FileUploadPacer
	{
		double nextUpload;
		long rateBytes;

		internal double WaitTime( double now, long currentRateBytes )
		{
			if ( rateBytes != currentRateBytes )
			{
				// Keep existing debt when a rate tightens; clear it if unlimited or raised.
				if ( currentRateBytes <= 0 || currentRateBytes > rateBytes )
					nextUpload = now;
				rateBytes = currentRateBytes;
			}

			if ( rateBytes <= 0 ) return 0;
			return nextUpload > now ? nextUpload - now : 0;
		}

		internal void Charge( double now, int bytes, long currentRateBytes )
		{
			rateBytes = currentRateBytes;
			if ( rateBytes <= 0 ) return;
			nextUpload = now + bytes / (double)rateBytes;
		}
	}

	FileUploadPacer fileUploadPacer;

	internal static long GlobalFileUploadRateBytes => FileUploadKiB > 0 ? FileUploadKiB * 1024L : 0;

	internal double FileUploadWait( double now ) => fileUploadPacer.WaitTime( now, GlobalFileUploadRateBytes );

	internal void ChargeFileUpload( double now, int bytes ) => fileUploadPacer.Charge( now, bytes, GlobalFileUploadRateBytes );

	// Only charge a part when its read starts. A departing client leaves no queued reservations.
	internal double FileUploadDelay( double now, int bytes )
	{
		var wait = FileUploadWait( now );
		if ( wait > 0 ) return wait;
		ChargeFileUpload( now, bytes );
		return 0;
	}

	// Registration order is transmission order: package requirements must precede scripts that use them.
	readonly List<StringTable> tables = new();

	/// <summary>
	/// String tables should all get installed at this point.
	/// </summary>
	void InstallStringTables()
	{
		InstallTable( ConnectionInfo.StringTable );
		IGameInstanceDll.Current?.InstallNetworkTables( this );
	}

	/// <summary>
	/// Install a network table. If we're the host then this table will
	/// be sent to all clients.. but only if they have the same named network
	/// table installed.
	/// </summary>
	public void InstallTable( StringTable table )
	{
		if ( !tables.Contains( table ) )
		{
			tables.Add( table );
		}
	}

	void TableMessage( InternalMessageType type, NetworkMessage msg )
	{
		if ( !msg.Source.IsHost ) return;

		var progress = msg.Source.Id == _pendingHostId ? MigrationProgress() : default;

		var tableName = msg.Data.Read<string>();

		var table = tables.FirstOrDefault( x => x.Name == tableName );
		if ( table == null )
		{
			Log.Warning( $"No data table called '{tableName}' installed! [{msg.Source.State}]" );
			return;
		}

		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.StringTable, msg.Data.Length );

		if ( type == InternalMessageType.TableSnapshot )
		{
			table.ReadSnapshot( msg.Data );
		}

		if ( type == InternalMessageType.TableUpdated )
		{
			table.ReadUpdate( msg.Data );
		}

		// The new host moved someone on, it's getting there
		if ( msg.Source.Id == _pendingHostId && MigrationProgress() != progress )
			_timeSincePendingHost = 0;
	}

	/// <summary>
	/// Changes as the host takes connections in and through their states, not with pings and the like.
	/// </summary>
	(int, int) MigrationProgress() => (ConnectionInfo.All.Count, ConnectionInfo.All.Values.Sum( c => (int)c.State ));

	public void SendTableUpdates()
	{
		// Only the host sends updated changes
		if ( !IsHost )
		{
			foreach ( var table in tables )
			{
				table.ClearChanges();
			}

			return;
		}

		foreach ( var table in tables )
		{
			if ( !table.HasChanged )
				continue;

			var bs = ByteStream.Create( 512 );
			bs.Write( InternalMessageType.TableUpdated );
			bs.Write( table.Name );
			table.BuildUpdateMessage( ref bs );

			// send this update to anyone that has got string snapshots already
			Broadcast( bs, Connection.ChannelState.Welcome );

			table.ClearChanges();
			table.OnSent?.Invoke();

			bs.Dispose();
		}
	}
}
