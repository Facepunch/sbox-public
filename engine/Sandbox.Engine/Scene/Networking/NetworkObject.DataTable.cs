using Sandbox.Network;

namespace Sandbox;

internal sealed partial class NetworkObject
{
	internal NetworkTable dataTable;

	/// <summary>
	/// Get a deterministic property slot for use with a network table.
	/// </summary>
	internal static int GetPropertySlot( int propertyIdent, Guid guid )
	{
		//
		// https://github.com/dotnet/runtime/blob/457c6b709b54b354efd8d36a9b5c03db53494612/docs/design/security/System.HashCode.md?plain=1#L52
		// tony: If we were to use System.HashCode.Combine here, it would be non-deterministic across different processes for "security reasons" - what the fuck
		//
		return guid.GetHashCode() ^ propertyIdent;
	}

	void CreateDataTable()
	{
		dataTable?.Dispose();
		dataTable = new( this );

		RegisterPropertiesRecursive( GameObject );
	}

	internal void RegisterPropertiesRecursive( GameObject go = null, bool gameObjects = true, bool components = true )
	{
		go ??= GameObject;
		go.RegisteredNetworkObject = this;

		if ( gameObjects )
		{
			RegisterProperties( go, go.Id );
		}

		if ( components )
		{
			foreach ( var component in go.Components.GetAll() )
			{
				// Not networked: each peer keeps its own, as it isn't sent either
				if ( component is null || component.Flags.Contains( ComponentFlags.NotNetworked ) ) continue;
				RegisterProperties( component, component.Id );
			}
		}

		foreach ( var child in go.Children )
		{
			if ( child.NetworkMode != NetworkMode.Snapshot || child.Flags.Contains( GameObjectFlags.NotNetworked ) ) continue;
			// Conna: pass false here so that we don't add properties from child GameObjects. We only
			// want to add properties from components on child GameObjects. This is because we don't
			// want to add potentially hundreds of entries for OwnerTransfer, etc.
			RegisterPropertiesRecursive( child, false );
		}

		if ( go != GameObject )
			return;

		RefreshKeepsAwake();

		// Polled entries need a pending object even if they haven't reported a change.
		if ( dataTable.HasPollEntries )
			MarkDirty();
	}

	private Func<Connection, bool> _hasControlCondition;

	internal void RegisterProperties( object instance, Guid guid )
	{
		var type = instance.GetType();
		var component = instance as Component;

		// Register all our Sync properties with the data table.
		foreach ( var propertyAndAttribute in ReflectionQueryCache.SyncProperties( type ) )
		{
			try
			{
				var identity = GetPropertySlot( propertyAndAttribute.NameHash, guid );

				// Refreshes revisit existing slots. Keep their state without allocating unused accessors.
				if ( dataTable.IsRegistered( identity ) ) continue;

				// One the component keeps to each peer
				if ( component is not null && !component.IsSynced( propertyAndAttribute.Property.Name ) ) continue;
				RegisterProperty( instance, propertyAndAttribute, identity );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Got exception when creating network table (reading {GameObject}.{propertyAndAttribute.Property.Name}) - {e.Message}" );
			}
		}
	}

	// Keep the accessor closures out of the already-registered path.
	private void RegisterProperty( object instance, ReflectionQueryCache.SyncVarPropertyAndAttribute propertyAndAttribute, int identity )
	{
		var isHostSync = propertyAndAttribute.Attribute.Flags.HasFlag( SyncFlags.FromHost );
#pragma warning disable CS0618 // Existing games still rely on Query polling.
		var isQuery = propertyAndAttribute.Attribute.Flags.HasFlag( SyncFlags.Query );
#pragma warning restore CS0618

		var entry = new NetworkTable.Entry
		{
			TargetType = propertyAndAttribute.Property.PropertyType,
			ControlCondition = isHostSync ? static c => c.IsHost : _hasControlCondition ??= HasControl,
			GetValue = () => propertyAndAttribute.Property.GetValue( instance ),
			SetValue = ( v ) => propertyAndAttribute.Property?.SetValue( instance, v ),
			Typed = NetworkTable.TypedAccess.Create( instance, propertyAndAttribute.Property ),
			NeedsQuery = isQuery,
			FromHost = isHostSync,
			DebugName = propertyAndAttribute.DebugName
		};

		dataTable.Register( identity, entry );
	}

	/// <summary>
	/// Write all reliable data table entries.
	/// </summary>
	byte[] WriteReliableData()
	{
		var data = ByteStream.Create( 32 );

		dataTable.WriteAllReliable( ref data );

		var bytes = data.ToArray();
		data.Dispose();

		return bytes;
	}

	/// <summary>
	/// Write all pending data table changes.
	/// </summary>
	byte[] WriteDataTable( bool full )
	{
		if ( !dataTable.HasAnyChanges && !full )
			return null;

		var data = ByteStream.Create( 32 );

		if ( full )
			dataTable.WriteAll( ref data );
		else
			dataTable.WriteChanged( ref data );

		var bytes = data.ToArray();
		data.Dispose();

		return bytes;
	}

	/// <summary>
	/// Read the network table data.
	/// </summary>
	private void ReadDataTable( byte[] data, NetworkTable.ReadFilter filter = null, Connection source = null )
	{
		if ( data is null ) return;

		// An owner only writes the slots it controls, [Sync( SyncFlags.FromHost )] stays with the host
		if ( source is not null && !source.IsHost )
		{
			var inner = filter;
			filter = ( slot, entry ) => entry.HasControl( source ) && (inner is null || inner( slot, entry ));
		}

		var reader = ByteStream.CreateReader( data );
		dataTable.Read( ref reader, filter, source );
		reader.Dispose();
	}
}
