using System;

namespace Editor;

/// <summary>
/// An editor object that's destroyed explicitly, and hears about it.
/// </summary>
public partial class QObject : IValid
{
	bool _initialized;
	bool _destroying;
	bool _destroyed;
	Dictionary<string, string> _properties;

	QObject _owner;
	List<QObject> _owned;

	bool IValid.IsValid => IsValid;

	/// <summary>
	/// False from the moment <see cref="Destroy"/> is called.
	/// </summary>
	[Hide]
	public bool IsValid => _initialized && !_destroying;

	/// <summary>
	/// Start being valid and receiving editor events.
	/// </summary>
	private protected void Initialize()
	{
		ThreadSafe.AssertIsMainThread();

		_initialized = true;
		EditorEvent.Register( this );
	}

	/// <summary>
	/// Called when it has been destroyed, some time after <see cref="Destroy"/>.
	/// </summary>
	public virtual void OnDestroyed()
	{

	}

	/// <summary>
	/// Destroy this and everything it owns. It stops being valid now, but what is running on it can finish:
	/// <see cref="OnDestroyed"/> comes before the next frame.
	/// </summary>
	public void Destroy()
	{
		if ( _destroying )
			return;

		_destroying = true;

		EditorEvent.Unregister( this );

		if ( !_initialized )
			return;

		OnDestroyingLater();
		PostedEvents.Destroy( this );
	}

	/// <summary>
	/// It's going to be destroyed: get it out of sight.
	/// </summary>
	internal virtual void OnDestroyingLater()
	{

	}

	/// <summary>
	/// Destroy it without waiting, because its turn came or what owns it is being destroyed.
	/// </summary>
	internal void DestroyNow()
	{
		if ( _destroyed )
			return;

		_destroyed = true;

		if ( !_destroying )
		{
			_destroying = true;
			EditorEvent.Unregister( this );
		}

		SetParent( null );
		OnDestroying();
		while ( _owned is { Count: > 0 } ) _owned[^1].DestroyNow();

		Guard.Run( this, static x => x.OnDestroyed() );
	}

	/// <summary>
	/// Let go of everything. Whatever it owns is destroyed from here, so children go before their parent.
	/// </summary>
	internal virtual void OnDestroying()
	{

	}

	/// <summary>
	/// Be destroyed along with another object, or with null no longer be. Widgets have their parent instead.
	/// </summary>
	internal void SetParent( QObject owner )
	{
		if ( _owner == owner ) return;

		_owner?._owned.Remove( this );
		_owner = owner;
		if ( owner is not null ) (owner._owned ??= new()).Add( this );
	}

	internal bool IsOwnedBy( QObject owner ) => _owner == owner;

	/// <summary>
	/// Set a property for stylesheets to select on, as in [name="value"].
	/// </summary>
	public void SetProperty( string name, bool value ) => SetProperty( name, value ? "true" : "false" );

	/// <inheritdoc cref="SetProperty(string, bool)"/>
	public void SetProperty( string name, float value ) => SetProperty( name, value.ToString( System.Globalization.CultureInfo.InvariantCulture ) );

	/// <inheritdoc cref="SetProperty(string, bool)"/>
	public void SetProperty( string name, string value )
	{
		_properties ??= new( StringComparer.OrdinalIgnoreCase );
		if ( _properties.TryGetValue( name, out var old ) && old == value ) return;

		_properties[name] = value;
		OnPropertySet();
	}

	internal string GetProperty( string name ) => _properties?.GetValueOrDefault( name );

	private protected virtual void OnPropertySet() { }

	/// <summary>
	/// Keep a property of this in step with something else.
	/// </summary>
	public Sandbox.Bind.Builder Bind( string targetName, Action onChanged = null )
	{
		var bb = new Sandbox.Bind.Builder
		{
			system = Sandbox.Internal.GlobalToolsNamespace.BindSystem
		};

		return bb.Set( this, targetName, onChanged );
	}
}

/// <summary>
/// Runs code that belongs to a widget's author: an exception in it is reported, and doesn't stop the rest of the editor.
/// </summary>
internal static class Guard
{
	public static void Run<T>( T target, Action<T> action )
	{
		try
		{
			action( target );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	public static R Run<T, R>( T target, Func<T, R> function, R otherwise = default )
	{
		try
		{
			return function( target );
		}
		catch ( Exception e )
		{
			Log.Error( e );
			return otherwise;
		}
	}
}
