using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sandbox.Network;

namespace Sandbox;

public abstract partial class Component
{
	[ActionGraphInclude, Icon( "wifi" )]
	public GameObject.NetworkAccessor Network => GameObject.Network;

	private Dictionary<string, IInterpolatedSyncVar> InterpolatedVars;

	internal void ClearInterpolatedVars() => InterpolatedVars?.Clear();

	/// <summary>
	/// True if this is a networked object and is owned by another client. This means that we're
	/// not controlling this object, so shouldn't try to move it or anything.
	/// </summary>
	public bool IsProxy => GameObject.IsProxy;

	/// <summary>
	/// Whether one of this component's <see cref="SyncAttribute">[Sync]</see> properties is networked. Asked when the
	/// property would go into its object's network table: one that doesn't stays each peer's own, to read and to
	/// write. The answer has to be the same on every peer and never change once the object is networked, so what it
	/// depends on is read in <see cref="OnDeserializing"/>.
	/// </summary>
	internal virtual bool IsSynced( string property ) => true;

	/// <summary>
	/// Called with the component's JSON as it starts to deserialize. Its properties are read later, at the end of the
	/// batch when there is one, which is after a network table made in that batch: this is for what's needed before.
	/// </summary>
	internal virtual void OnDeserializing( System.Text.Json.Nodes.JsonObject node ) { }

	[EditorBrowsable( EditorBrowsableState.Never )]
	protected void __sync_SetValue<T>( in WrappedPropertySet<T> p ) => WriteNetworkProperty( p );

	internal void WriteNetworkProperty<T>( in WrappedPropertySet<T> p, in ScriptPropertyWrite<T> write = default )
	{
		try
		{
			// If we aren't valid, then just set the property value anyway.
			if ( !IsValid )
			{
				write.Apply( p );
				return;
			}

			// If it's the same value, just call the original setter because
			// we don't want to do all the logic below for the same value.
			// Obviously, if we're reading changes from the network, then we
			// should just allow all the logic to go through.
			if ( !NetworkTable.IsReadingChanges && !NetworkTable.HasReflectionEquality<T>() )
			{
				var currentValue = write.Read( p );

				if ( EqualityComparer<T>.Default.Equals( currentValue, p.Value ) )
				{
					write.Apply( p );
					return;
				}
			}

			var root = GameObject.FindNetworkRoot();
			var slot = NetworkObject.GetPropertySlot( p.MemberIdent, Id );

			if ( root is null )
			{
				write.Apply( p );
				return;
			}

			var net = root._net;

			if ( !net.dataTable.IsRegistered( slot ) )
			{
				write.Apply( p );
				return;
			}

			if ( !net.dataTable.HasControl( slot ) )
			{
				if ( !NetworkTable.IsReadingChanges )
					return;

				var attribute = p.GetAttribute<SyncAttribute>();
				var interpolate = attribute is not null && (attribute.Flags & SyncFlags.Interpolate) != 0;

				if ( interpolate && p.Value is not null )
				{
					var interpolated = GetOrCreateInterpolatedVar( p.Value, p.PropertyName );
					interpolated?.Update( p.Value );
				}

				write.Apply( p );
				return;
			}

			if ( net.dataTable.UpdateSlotHash( slot, p.Value ) )
				net.MarkDirty();

			write.Apply( p );
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Exception when setting {p.TypeName}.{p.PropertyName} - {e.Message}" );
		}
	}

	[EditorBrowsable( EditorBrowsableState.Never )]
	protected T __sync_GetValue<T>( WrappedPropertyGet<T> p )
	{
		var attribute = p.GetAttribute<SyncAttribute>();
		if ( attribute is null || (attribute.Flags & SyncFlags.Interpolate) == 0 )
		{
			return p.Value;
		}

		var buffer = GetNetworkInterpolation<T>( p.MemberIdent, p.PropertyName );
		return buffer is null ? p.Value : buffer.Query( Time.NowDouble );
	}

	/// <summary>
	/// Native and script getters use the same typed buffer, and only on a proxy with snapshots.
	/// </summary>
	internal InterpolatedSyncVar<T> GetNetworkInterpolation<T>( int identity, string name )
	{
		if ( !IsValid || GameObject.FindNetworkRoot() is not { } root || InterpolatedVars is null )
		{
			return null;
		}

		var dataTable = root._net.dataTable;
		var slot = NetworkObject.GetPropertySlot( identity, Id );
		if ( !dataTable.IsRegistered( slot ) || dataTable.HasControl( slot ) )
		{
			return null;
		}

		return InterpolatedVars.TryGetValue( name, out var buffer ) && !buffer.IsEmpty
			? (InterpolatedSyncVar<T>)buffer : null;
	}

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T>( in WrappedMethod m, T[] argument )
	{
		Rpc.OnCallInstanceRpc( GameObject, this, m, [argument] );
	}

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper( in WrappedMethod m, params object[] argumentList )
	{
		Rpc.OnCallInstanceRpc( GameObject, this, m, argumentList );
	}

	// Generated RPC wrappers bind to these before the object array overload, so arguments aren't boxed

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper( in WrappedMethod m ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs() );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1>( in WrappedMethod m, T1 a1 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1>( a1 ) );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1, T2>( in WrappedMethod m, T1 a1, T2 a2 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1, T2>( a1, a2 ) );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1, T2, T3>( in WrappedMethod m, T1 a1, T2 a2, T3 a3 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1, T2, T3>( a1, a2, a3 ) );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1, T2, T3, T4>( in WrappedMethod m, T1 a1, T2 a2, T3 a3, T4 a4 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1, T2, T3, T4>( a1, a2, a3, a4 ) );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1, T2, T3, T4, T5>( in WrappedMethod m, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1, T2, T3, T4, T5>( a1, a2, a3, a4, a5 ) );

	[EditorBrowsable( EditorBrowsableState.Never )]
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	protected void __rpc_Wrapper<T1, T2, T3, T4, T5, T6>( in WrappedMethod m, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6 ) => Rpc.OnCallInstanceRpc( GameObject, this, m, new RpcArgs<T1, T2, T3, T4, T5, T6>( a1, a2, a3, a4, a5, a6 ) );

	/// <summary>
	/// Get or create a new interpolated variable. This will set the current interpolated value to the
	/// provided one if it hasn't been created yet.
	/// </summary>
	private InterpolatedSyncVar<T> GetOrCreateInterpolatedVar<T>( T value, string propertyName )
	{
		if ( InterpolatedVars is not null && InterpolatedVars.TryGetValue( propertyName, out var i ) )
			return (InterpolatedSyncVar<T>)i;

		var interpolator = IInterpolatedSyncVar.Create( value );

		if ( interpolator is null )
			return null;

		var interpolated = new InterpolatedSyncVar<T>( interpolator );
		InterpolatedVars ??= new();
		InterpolatedVars[propertyName] = interpolated;

		return interpolated;
	}
}
