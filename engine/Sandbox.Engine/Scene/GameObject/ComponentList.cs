using Sandbox.Engine;
using System.Buffers;
using System.Runtime.CompilerServices;
namespace Sandbox;

/// <summary>
/// Flags to search for Components.
/// I've named this something generic because I think we can re-use it to search for GameObjects too.
/// </summary>
[Flags, Expose]
public enum FindMode
{
	/// <summary>
	/// Components that are enabled
	/// </summary>
	Enabled = 1,

	/// <summary>
	/// Components that are disabled
	/// </summary>
	Disabled = 2,

	/// <summary>
	/// Components in this object
	/// </summary>
	InSelf = 4,

	/// <summary>
	/// Components in our parent
	/// </summary>
	InParent = 8,

	/// <summary>
	/// Components in all ancestors (parent, their parent, their parent, etc)
	/// </summary>
	InAncestors = 16,

	/// <summary>
	/// Components in our children
	/// </summary>
	InChildren = 32,

	/// <summary>
	/// Components in all decendants (our children, their children, their children etc)
	/// </summary>
	InDescendants = 64,

	[Hide]
	EnabledInSelf = Enabled | InSelf,

	[Hide]
	EnabledInSelfAndDescendants = Enabled | InSelf | InDescendants,

	[Hide]
	EnabledInSelfAndChildren = Enabled | InSelf | InChildren,

	[Hide]
	DisabledInSelf = Disabled | InSelf,

	[Hide]
	DisabledInSelfAndDescendants = Disabled | InSelf | InDescendants,

	[Hide]
	DisabledInSelfAndChildren = Disabled | InSelf | InChildren,

	[Hide]
	EverythingInSelf = Enabled | InSelf | Disabled,

	[Hide]
	EverythingInSelfAndDescendants = Enabled | InSelf | Disabled | InDescendants,

	[Hide]
	EverythingInSelfAndChildren = Enabled | InSelf | Disabled | InChildren,

	[Hide]
	EverythingInSelfAndParent = Enabled | InSelf | Disabled | InParent,

	[Hide]
	EverythingInSelfAndAncestors = Enabled | InSelf | Disabled | InAncestors,

	[Hide]
	EverythingInAncestors = Enabled | Disabled | InAncestors,

	[Hide]
	EverythingInChildren = Enabled | Disabled | InChildren,

	[Hide]
	EverythingInDescendants = Enabled | Disabled | InDescendants,
}

/// <summary>
/// Provides access to a game object's components and methods to create and find them.
/// </summary>
[Expose]
public class ComponentList
{
	static readonly ProfileScope CpuCreate = new( "Component.Create" );

	readonly GameObject go;

	/// <summary>
	/// This is the hard list of components.
	/// This isn't a HashSet because we need the order to stay.
	/// Lazily initialized so GameObjects without components don't allocate.
	/// </summary>
	List<Component> _internalList;
	List<Component> _list => _internalList ??= new List<Component>();

	internal ComponentList( GameObject o )
	{
		go = o;
	}

	/// <summary>
	/// Get all components, including disabled ones
	/// </summary>
	public IEnumerable<Component> GetAll()
	{
		return _internalList is null ? Enumerable.Empty<Component>() : _list;
	}

	/// <summary>
	/// Hotload has occurred
	/// </summary>
	internal void OnHotload()
	{
		if ( _internalList is null ) return;
		_list.RemoveAll( x => x is null );
	}

	/// <summary>
	/// Add a component of this type
	/// </summary>
	public Component Create( TypeDescription type, bool startEnabled = true )
	{
		using var cpu = CpuCreate.Start();
		if ( !type.TargetType.IsAssignableTo( typeof( Component ) ) )
			return null;

		using var batch = CallbackBatch.Batch();

		var t = type.Create<Component>();
		t.GameObject = go;
		_list.Add( t );

		t.Enabled = startEnabled;
		go.OnComponentAdded( t );

		return t;
	}

	/// <summary>
	/// Add a component of this type
	/// </summary>
	public T Create<T>( bool startEnabled = true ) where T : Component, new()
	{
		using var cpu = CpuCreate.Start();
		using var batch = CallbackBatch.Batch();
		var t = new T();

		t.GameObject = go;
		_list.Add( t );

		t.InitializeComponent();
		t.Enabled = startEnabled;
		go.OnComponentAdded( t );

		return t;
	}

	/// <summary>
	/// Add a component of this type
	/// </summary>
	internal Component Create( Type type, bool startEnabled = true )
	{
		using var cpu = CpuCreate.Start();
		if ( !type.IsAssignableTo( typeof( Component ) ) )
			return null;

		using var batch = CallbackBatch.Batch();

		// TypeLibrary caches a compiled parameterless factory, much cheaper than Activator.CreateInstance
		var t = GlobalContext.Current.TypeLibrary?.GetType( type )?.Create<Component>() ?? (Component)Activator.CreateInstance( type );

		t.GameObject = go;
		_list.Add( t );

		t.InitializeComponent();
		t.Enabled = startEnabled;
		go.OnComponentAdded( t );

		return t;
	}

	/// <summary>
	/// Get a component of this type
	/// </summary>
	public T Get<T>( FindMode search )
	{
		if ( go.IsDestroyed ) return default;

		return TryFindFirst<T>( search, out var found ) ? found : default;
	}

	/// <summary>
	/// Get a component of this type
	/// </summary>
	public Component Get( Type type, FindMode find = FindMode.EnabledInSelf )
	{
		return GetAll( type, find ).FirstOrDefault();
	}

	/// <summary>
	/// Get all components of this type
	/// </summary>
	public IEnumerable<Component> GetAll( Type type, FindMode find )
	{
		return GetAll<Component>( find ).Where( x => x.GetType().IsAssignableTo( type ) );
	}

	/// <summary>
	/// Get all components
	/// </summary>
	public IEnumerable<Component> GetAll( FindMode find ) => GetAll<Component>( find );

	/// <summary>
	/// Get a list of components on this game object, optionally recurse when deep is true
	/// </summary>
	public IEnumerable<T> GetAll<T>( FindMode find = FindMode.InSelf | FindMode.Enabled | FindMode.InDescendants )
	{
		if ( go.IsDestroyed
			|| (find.Contains( FindMode.Enabled ) && !find.Contains( FindMode.Disabled ) && !go.Enabled)
			|| (Count == 0 && go.Children.Count == 0 && (find & (FindMode.InParent | FindMode.InAncestors)) == 0) )
			return Enumerable.Empty<T>();

		// Collected on the stack, handed out as an exact-size array: nothing found allocates nothing
		var results = new GetAllResults<T>();
		CollectAll( ref results, find );
		return results.ToArray();
	}

	const int GetAllInline = 16;

	[InlineArray( GetAllInline )]
	struct GetAllBuffer<T>
	{
		T _element;
	}

	// The first 16 results go into a buffer on the stack, more into an array rented from the shared pool.
	// Given a list, everything goes into the list instead.
	struct GetAllResults<T>
	{
		readonly List<T> _list;
		GetAllBuffer<T> _inline;
		T[] _rented;
		int _count;

		internal GetAllResults( List<T> list ) => _list = list;

		internal void Add( T item )
		{
			if ( _list is not null )
			{
				_list.Add( item );
				return;
			}

			if ( _count < GetAllInline )
			{
				_inline[_count++] = item;
				return;
			}

			if ( _rented is null )
			{
				_rented = ArrayPool<T>.Shared.Rent( GetAllInline * 4 );
				((ReadOnlySpan<T>)_inline).CopyTo( _rented );
			}
			else if ( _count == _rented.Length )
			{
				var larger = ArrayPool<T>.Shared.Rent( _count * 2 );
				_rented.AsSpan().CopyTo( larger );
				ArrayPool<T>.Shared.Return( _rented, true );
				_rented = larger;
			}

			_rented[_count++] = item;
		}

		/// <summary>
		/// The results as an exact-size array. Gives the rented array back, so call it once.
		/// </summary>
		internal T[] ToArray()
		{
			if ( _count == 0 ) return Array.Empty<T>();
			if ( _rented is null ) return ((ReadOnlySpan<T>)_inline)[.._count].ToArray();

			var results = _rented.AsSpan( 0, _count ).ToArray();
			ArrayPool<T>.Shared.Return( _rented, true );
			_rented = null;
			return results;
		}
	}

	/// <summary>
	/// Find the same components as <see cref="GetAll{T}(FindMode)"/>, in the same order, without allocating a list.
	/// They're found as you iterate, so don't add, remove or reparent components or GameObjects in the loop.
	/// Use it with <c>foreach</c>: LINQ on it boxes the query and its enumerator, which costs more than <see cref="GetAll{T}(FindMode)"/>.
	/// </summary>
	internal ComponentQuery<T> Query<T>( FindMode find = FindMode.InSelf | FindMode.Enabled | FindMode.InDescendants ) => new( go, find );

	/// <summary>
	/// Append matching components to reusable engine-owned storage.
	/// </summary>
	internal void GetAll<T>( List<T> results, FindMode find )
	{
		if ( go.IsDestroyed ) return;

		var collector = new GetAllResults<T>( results );
		CollectAll( ref collector, find );
	}

	// This is an incredibly hot code path, even the slightest change should be verified with benchmarks.
	private void CollectAll<T>( ref GetAllResults<T> results, FindMode find )
	{
		bool enabledOnly = find.Contains( FindMode.Enabled );
		bool disabledOnly = find.Contains( FindMode.Disabled );

		if ( enabledOnly == disabledOnly )
		{
			enabledOnly = false;
			disabledOnly = false;
		}

		if ( enabledOnly && !go.Enabled ) return;

		//
		// Find in self
		//
		if ( find.Contains( FindMode.InSelf ) && _internalList is not null )
		{
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;

				if ( enabledOnly && !component.Active ) continue;
				if ( disabledOnly && component.Active ) continue;

				if ( component is T c )
				{
					results.Add( c );
				}
			}
		}

		//
		// Find in children
		//
		if ( find.Contains( FindMode.InChildren ) || find.Contains( FindMode.InDescendants ) )
		{
			var childFlags = find | FindMode.InSelf;
			childFlags &= ~FindMode.InParent;
			childFlags &= ~FindMode.InAncestors;

			// If we're not searching all descendants then remove the InChildren flag
			if ( !find.Contains( FindMode.InDescendants ) )
			{
				childFlags &= ~FindMode.InChildren;
			}

			for ( int i = 0; i < go.Children.Count; i++ )
			{
				var child = go.Children[i];
				if ( child.IsValid() )
				{
					child.Components.CollectAll( ref results, childFlags );
				}
			}
		}

		//
		// Find in parent
		//
		if ( find.Contains( FindMode.InParent ) || find.Contains( FindMode.InAncestors ) )
		{
			var parentFlags = find | FindMode.InSelf;
			parentFlags &= ~FindMode.InChildren;
			parentFlags &= ~FindMode.InDescendants;

			// If we're not searching all ancestors then remove the InParent flag
			if ( !find.Contains( FindMode.InAncestors ) )
			{
				parentFlags &= ~FindMode.InParent;
			}

			if ( go.Parent is not null && go.Parent is PrefabScene or not Scene )
			{
				go.Parent.Components.CollectAll( ref results, parentFlags );
			}
		}
	}

	// First-match twin of CollectAll. Same traversal order, so Get<T> returns what
	// GetAll<T>().FirstOrDefault() did, without building the list.
	private bool TryFindFirst<T>( FindMode find, out T result )
	{
		result = default;

		bool enabledOnly = find.Contains( FindMode.Enabled );
		bool disabledOnly = find.Contains( FindMode.Disabled );

		if ( enabledOnly == disabledOnly )
		{
			enabledOnly = false;
			disabledOnly = false;
		}

		if ( enabledOnly && !go.Enabled ) return false;

		if ( find.Contains( FindMode.InSelf ) && _internalList is not null )
		{
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;
				if ( enabledOnly && !component.Active ) continue;
				if ( disabledOnly && component.Active ) continue;

				if ( component is T c )
				{
					result = c;
					return true;
				}
			}
		}

		if ( find.Contains( FindMode.InChildren ) || find.Contains( FindMode.InDescendants ) )
		{
			var childFlags = find | FindMode.InSelf;
			childFlags &= ~(FindMode.InParent | FindMode.InAncestors);
			if ( !find.Contains( FindMode.InDescendants ) ) childFlags &= ~FindMode.InChildren;

			for ( int i = 0; i < go.Children.Count; i++ )
			{
				var child = go.Children[i];
				if ( child.IsValid() && child.Components.TryFindFirst( childFlags, out result ) ) return true;
			}
		}

		if ( find.Contains( FindMode.InParent ) || find.Contains( FindMode.InAncestors ) )
		{
			var parentFlags = find | FindMode.InSelf;
			parentFlags &= ~(FindMode.InChildren | FindMode.InDescendants);
			if ( !find.Contains( FindMode.InAncestors ) ) parentFlags &= ~FindMode.InParent;

			if ( go.Parent is not null && go.Parent is PrefabScene or not Scene )
				return go.Parent.Components.TryFindFirst( parentFlags, out result );
		}

		return false;
	}

	internal void Execute<T>( Action<T> action, FindMode find = FindMode.EnabledInSelfAndDescendants )
	{
		switch ( find )
		{
			// Most common case has a fast path
			case FindMode.EnabledInSelfAndDescendants:
				ExecuteEnabledInSelfAndDescendants( action );
				break;
			default:
				ExecuteGeneric( action, find );
				break;
		}
	}

	// Calling this directly is faster than going through Execute
	internal void ExecuteEnabledInSelfAndDescendants<T>( Action<T> action )
	{
		if ( !go.IsValid() || !go.Enabled ) return;
		var profiling = Profiler.ScopesActive;

		if ( _internalList is not null )
		{
			// Check components on this GameObject
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;

				if ( component is T target && component.Active )
				{
					using var cpu = profiling ? ProfileCallbackScopes.ForType( component.GetType(), Sandbox.Scene.EventScopeName<T>.Value ).Start() : default;
					action.Invoke( target );
				}
			}
		}

		// Recurse to children
		for ( int i = go.Children.Count - 1; i >= 0; i-- )
		{
			if ( i >= go.Children.Count )
				continue;

			var child = go.Children[i];
			if ( !child.IsValid() ) continue;

			child.Components.ExecuteEnabledInSelfAndDescendants( action );
		}
	}

	// State-passing variant, to avoid closure/delegate allocations
	internal void ExecuteEnabledInSelfAndDescendants<T, TState>( in TState state, Action<T, TState> action )
	{
		if ( !go.IsValid() || !go.Enabled ) return;
		var profiling = Profiler.ScopesActive;

		if ( _internalList is not null )
		{
			// Check components on this GameObject
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;

				if ( component is T target && component.Active )
				{
					using var cpu = profiling ? ProfileCallbackScopes.ForType( component.GetType(), Sandbox.Scene.EventScopeName<T>.Value ).Start() : default;
					action.Invoke( target, state );
				}
			}
		}

		// Recurse to children
		for ( int i = go.Children.Count - 1; i >= 0; i-- )
		{
			if ( i >= go.Children.Count )
				continue;

			var child = go.Children[i];
			if ( !child.IsValid() ) continue;

			child.Components.ExecuteEnabledInSelfAndDescendants( in state, action );
		}
	}

	internal delegate void RefAction<T, TState>( T target, ref TState state );

	// Ref state variant, for listeners that modify the state (like OnEyeAngles)
	internal void ExecuteEnabledInSelfAndDescendants<T, TState>( ref TState state, RefAction<T, TState> action )
	{
		if ( !go.IsValid() || !go.Enabled ) return;

		if ( _internalList is not null )
		{
			// Check components on this GameObject
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;

				if ( component is T target && component.Active )
				{
					action.Invoke( target, ref state );
				}
			}
		}

		// Recurse to children
		for ( int i = go.Children.Count - 1; i >= 0; i-- )
		{
			if ( i >= go.Children.Count )
				continue;

			var child = go.Children[i];
			if ( !child.IsValid() ) continue;

			child.Components.ExecuteEnabledInSelfAndDescendants( ref state, action );
		}
	}

	private void ExecuteGeneric<T>( Action<T> action, FindMode find = FindMode.EnabledInSelfAndDescendants )
	{
		var profiling = Profiler.ScopesActive;
		bool enabledOnly = find.Contains( FindMode.Enabled );
		bool disabledOnly = find.Contains( FindMode.Disabled );

		if ( enabledOnly == disabledOnly )
		{
			enabledOnly = false;
			disabledOnly = false;
		}

		if ( enabledOnly && !go.Enabled ) return;

		//
		// Execute in self
		//
		if ( find.Contains( FindMode.InSelf ) && _internalList is not null )
		{
			for ( int i = 0; i < _list.Count; i++ )
			{
				var component = _list[i];
				if ( component is null ) continue;

				if ( enabledOnly && !component.Active ) continue;
				if ( disabledOnly && component.Active ) continue;

				if ( component is T target )
				{
					using var cpu = profiling ? ProfileCallbackScopes.ForType( component.GetType(), Sandbox.Scene.EventScopeName<T>.Value ).Start() : default;
					action.Invoke( target );
				}
			}
		}

		//
		// Execute in children
		//
		if ( find.Contains( FindMode.InChildren ) || find.Contains( FindMode.InDescendants ) )
		{
			var childFlags = find | FindMode.InSelf;
			childFlags &= ~FindMode.InParent;
			childFlags &= ~FindMode.InAncestors;

			// If we're not searching all descendants then remove the InChildren flag
			if ( !find.Contains( FindMode.InDescendants ) )
			{
				childFlags &= ~FindMode.InChildren;
			}

			for ( int i = 0; i < go.Children.Count; i++ )
			{
				var child = go.Children[i];
				if ( child.IsValid() )
				{
					child.Components.Execute( action, childFlags );
				}
			}
		}

		//
		// Execute in parent
		//
		if ( find.Contains( FindMode.InParent ) || find.Contains( FindMode.InAncestors ) )
		{
			var parentFlags = find | FindMode.InSelf;
			parentFlags &= ~FindMode.InChildren;
			parentFlags &= ~FindMode.InDescendants;

			// If we're not searching all ancestors then remove the InParent flag
			if ( !find.Contains( FindMode.InAncestors ) )
			{
				parentFlags &= ~FindMode.InParent;
			}

			if ( go.Parent is not null && go.Parent is PrefabScene or not Scene )
			{
				go.Parent.Components.Execute( action, parentFlags );
			}
		}
	}

	/// <summary>
	/// Try to get this component
	/// </summary>
	public bool TryGet<T>( out T component, FindMode search = FindMode.EnabledInSelf )
	{
		component = Get<T>( search );

		return component is not null;
	}

	/// <summary>
	/// Allows linq style queries
	/// </summary>
	public Component FirstOrDefault( Func<Component, bool> value ) => _internalList is null ? null : _internalList.FirstOrDefault( value );

	/// <summary>
	/// Amount of components - including disabled
	/// </summary>
	public int Count => _internalList is null ? 0 : _internalList.Count;

	/// <summary>
	/// Raw indexed access, including disabled components and nulls. Avoids the boxed enumerator you get from GetAll().
	/// </summary>
	internal Component this[int index] => _internalList[index];

	public void ForEach<T>( string name, bool includeDisabled, Action<T> action )
	{
		if ( _internalList is null ) return;

		if ( !includeDisabled && !go.Active ) return;

		for ( int i = _list.Count - 1; i >= 0 && i < _list.Count; i-- )
		{
			Component c = _list[i];

			if ( c is null )
			{
				_list.RemoveAt( i );
				continue;
			}

			if ( !includeDisabled && !c.Active )
				continue;

			if ( c is not T t )
				continue;

			try
			{
				action( t );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when calling {name} on {c}: {e.Message}" );
			}
		}
	}

	public void ForEach( string name, bool includeDisabled, Action<Component> action ) => ForEach<Component>( name, includeDisabled, action );

	internal void RemoveNull()
	{
		if ( _internalList is null ) return;
		_list.RemoveAll( x => x is null );
	}

	internal void OnDestroyedInternal( Component baseComponent )
	{
		if ( _list.Remove( baseComponent ) )
		{
			go.OnComponentRemoved( baseComponent );
		}
	}

	internal int IndexOf( Component baseComponent )
	{
		return _internalList is null ? -1 : _list.IndexOf( baseComponent );
	}

	/// <summary>
	/// Move the position of the component in the list by delta (-1 means up one, 1 means down one)
	/// </summary>
	public void Move( Component baseComponent, int delta )
	{
		var i = _list.IndexOf( baseComponent );
		if ( i < 0 ) return;

		i += delta;

		if ( i < 0 ) i = 0;
		if ( i >= _list.Count ) i = _list.Count - 1;

		// Move the element
		_list.RemoveAt( _list.IndexOf( baseComponent ) );
		_list.Insert( i, baseComponent );
	}

	/// <summary>
	/// Move the component to a specific index in the list.
	/// If a component is already at that index, it will be swapped with the component being moved.
	/// </summary>
	internal void MoveToIndex( Component comp, int targetIndex )
	{
		var compIndex = _list.IndexOf( comp );

		_list[compIndex] = _list[targetIndex];
		_list[targetIndex] = comp;
	}

	//
	// Easy Modes
	//

	/// <summary>
	/// Find component on this gameobject
	/// </summary>
	public T Get<T>( bool includeDisabled = false )
	{
		var f = FindMode.InSelf;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find this component, if it doesn't exist - create it.
	/// </summary>
	public T GetOrCreate<T>( FindMode flags = FindMode.EverythingInSelf ) where T : Component, new()
	{
		if ( TryGet<T>( out var component, flags ) )
			return component;

		return Create<T>();
	}

	/// <summary>
	/// Find component on this gameobject's ancestors or on self
	/// </summary>
	public T GetInAncestorsOrSelf<T>( bool includeDisabled = false )
	{
		var f = FindMode.InSelf | FindMode.InAncestors;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's ancestors
	/// </summary>
	public T GetInAncestors<T>( bool includeDisabled = false )
	{
		var f = FindMode.InAncestors;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's decendants or on self
	/// </summary>
	public T GetInDescendantsOrSelf<T>( bool includeDisabled = false )
	{
		var f = FindMode.InSelf | FindMode.InDescendants;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's decendants
	/// </summary>
	public T GetInDescendants<T>( bool includeDisabled = false )
	{
		var f = FindMode.InDescendants;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's immediate children or on self
	/// </summary>
	public T GetInChildrenOrSelf<T>( bool includeDisabled = false )
	{
		var f = FindMode.InSelf | FindMode.InChildren;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's immediate children
	/// </summary>
	public T GetInChildren<T>( bool includeDisabled = false )
	{
		var f = FindMode.InChildren;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's parent or on self
	/// </summary>
	public T GetInParentOrSelf<T>( bool includeDisabled = false )
	{
		var f = FindMode.InSelf | FindMode.InParent;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject's parent
	/// </summary>
	public T GetInParent<T>( bool includeDisabled = false )
	{
		var f = FindMode.InParent;
		if ( !includeDisabled ) f |= FindMode.Enabled;

		return Get<T>( f );
	}

	/// <summary>
	/// Find component on this gameobject with the specified id
	/// </summary>
	public Component Get( Guid id )
	{
		return GetAll().FirstOrDefault( x => x.Id.Equals( id ) );
	}

	/// <summary>
	/// Adds a special component that will keep information about a missing component.
	/// This component just holds the raw json of this component.
	/// </summary>
	internal void AddMissing( MissingComponent missing )
	{
		missing.GameObject = go;
		_list.Add( missing );
		go.OnComponentAdded( missing );
	}
}

/// <summary>
/// Interface for types that reference a <see cref="ComponentList"/>, to provide
/// convenience method for accessing that list.
/// </summary>
[Expose, Title( "Component List" ), Icon( "apps" )]
public interface IComponentLister
{
	[ActionGraphIgnore]
	ComponentList Components { get; }

	[Title( "Create {T|Component}" )]
	public T Create<T>( bool startEnabled = true ) where T : Component, new()
	{
		return Components.Create<T>( startEnabled );
	}

	[Pure, Title( "Get {T|Component}" )]
	public T Get<[HasImplementation( typeof( Component ) )] T>( FindMode search = FindMode.EnabledInSelf )
	{
		return Components.Get<T>( search );
	}

	[Pure, Title( "Try Get {T|Component}" )]
	public bool TryGet<[HasImplementation( typeof( Component ) )] T>( out T component,
		FindMode search = FindMode.EnabledInSelf )
	{
		return Components.TryGet( out component, search );
	}

	[Pure, Title( "Get All {T|Component}" )]
	public IEnumerable<T> GetAll<[HasImplementation( typeof( Component ) )] T>( FindMode search = FindMode.EnabledInSelf )
	{
		return Components.GetAll<T>( search );
	}

	[Title( "Get or Create {T|Component}" )]
	public T GetOrCreate<T>( FindMode flags = FindMode.EverythingInSelf ) where T : Component, new()
	{
		return Components.GetOrCreate<T>( flags );
	}
}
