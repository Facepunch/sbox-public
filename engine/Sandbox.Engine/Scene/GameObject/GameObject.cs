using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// An object in the scene. Functionality is added using Components. A GameObject has a transform, which explains its position,
/// rotation and scale, relative to its parent. It also has a name, and can be enabled or disabled. When disabled, the GameObject
/// is still in the scene, but the components don't tick and are all disabled.
/// </summary>
[Expose, ActionGraphIgnore, ActionGraphExposeWhenCached]
public partial class GameObject : IJsonConvert, IComponentLister, BytePack.ISerializer
{
	static readonly ProfileScope CpuCreate = new( "GameObject.Create" );

	/// <summary>
	/// The scene that this GameObject is in.
	/// </summary>
	[ActionGraphInclude]
	public Scene Scene { get; private set; }

	GameTransform _gameTransform;

	/// <summary>
	/// Our position relative to our parent, or the scene if we don't have any parent.
	/// </summary>
	public GameTransform Transform => _gameTransform;

	/// <summary>
	/// The GameObject's name is usually used for debugging, and for finding it in the scene.
	/// </summary>
	[Property, ActionGraphInclude]
	public string Name
	{
		get => _name;
		set
		{
			_name = value ?? "Untitled Object";

			UpdateHumanReadableId();
		}
	}
	private string _name = "Untitled Object";

	/// <summary>
	/// Returns true of this is a root object. Root objects are parented to the scene.
	/// </summary>
	public bool IsRoot => Parent is Scene;

	/// <summary>
	/// Return the root GameObject. The root is the object that is parented to the scene - which could very much be this object.
	/// </summary>
	public GameObject Root
	{
		get
		{
			if ( IsRoot ) return this;
			return Parent?.Root;
		}
	}

	bool _enabled = true;

	/// <summary>
	/// This token source is expired when leaving the game session, or when the GameObject is disabled/destroyed.
	/// </summary>
	CancellationTokenSource enabledTokenSource;

	/// <summary>
	/// This token is cancelled when the GameObject ceases to exist, or is disabled
	/// </summary>
	public CancellationToken EnabledToken => enabledTokenSource?.Token ?? CancellationToken.None;

	/// <summary>
	/// Access components on this GameObject
	/// </summary>
	public ComponentList Components { get; private set; }

	/// <summary>
	/// Is this gameobject enabled?
	/// </summary>
	[Property, ActionGraphInclude]
	public bool Enabled
	{
		get => _enabled;
		set
		{
			if ( _enabled == value )
				return;

			_enabled = value;

			UpdateEnabledStatus();

			_net?.MarkDirty();
		}
	}

	internal TaskSource Task { get; set; }

	/// <summary>
	/// Create a new GameObject with the given name. Will be created enabled.
	/// </summary>
	public GameObject( string name ) : this( null, true, name )
	{
	}

	/// <summary>
	/// Create a new GameObject with the given enabled state and name.
	/// </summary>
	public GameObject( bool enabled, string name ) : this( null, enabled, name )
	{
	}

	/// <summary>
	/// Create a new GameObject with the given parent, enabled state and name.
	/// </summary>
	public GameObject( GameObject parent, bool enabled = true, string name = null )
	{
		using var cpu = CpuCreate.Start();
		Scene = this as Scene ?? parent?.Scene ?? Game.ActiveScene;
		parent ??= Scene;

		ThreadSafe.AssertIsMainThread();

		_gameTransform = new GameTransform( this );
		Components = new ComponentList( this );
		Tags = new GameTags( this );
		_enabled = enabled;

		Id = Guid.NewGuid();
		Name = name ?? "GameObject";
		Parent = parent;

		// seems like this is called automaically in OnEnabled?
		if ( enabled )
		{
			CreateTaskSource();
		}

		SceneMetrics.GameObjectsCreated++;
	}

	public GameObject( bool enabled ) : this( enabled, "GameObject" )
	{
	}

	public GameObject() : this( true, "GameObject" )
	{
	}

	public override string ToString()
	{
		return $"GameObject:{Name}";
	}

	/// <summary>
	/// Creates a new task source. Any Waits etc created by Task will be cancelled
	/// when the GameObject is disabled, or destroyed, or the game is exited.
	/// </summary>
	private void CreateTaskSource()
	{
		// cancel any previous tasks
		CancelTaskSource();

		enabledTokenSource = TaskSource.CreateLinkedTokenSource();
		Task = new TaskSource( enabledTokenSource.Token, Scene );
	}

	/// <summary>
	/// Cancel this task source
	/// </summary>
	private void CancelTaskSource()
	{
		enabledTokenSource?.Cancel();
		enabledTokenSource?.Dispose();
		enabledTokenSource = null;

		// Not just expired: it refers to the scene, which a destroyed object mustn't keep alive
		Task = TaskSource.Cancelled;
	}

	GameObject _parent;

	[ActionGraphInclude( AutoExpand = true )]
	public GameObject Parent
	{
		get => _parent;
		set
		{
			//
			// Scenes can't be parented, just ignore
			//
			if ( this is Scene ) return;

			//
			// If we set parent to null, switch it 
			//
			value ??= Scene;

			if ( _parent == value )
				return;

			if ( !CanChangeParent( value ) )
				return;

			SetParentInternal( value );

			if ( _net is null )
				return;

			Msg_SetParent( value.Id, false );
		}
	}

	/// <summary>
	/// Handles all internal common logic for setting the parent of this <see cref="GameObject"/>.
	/// </summary>
	void SetParentInternal( GameObject parent )
	{
		Assert.NotNull( parent );
		Assert.AreNotEqual( _parent, parent );

		if ( parent.IsAncestor( this ) )
		{
			Log.Warning( $"Illegal parentage" );
			return;
		}

		// Special handling when reparenting part of prefab instances
		// may need to convert nested prefab instances to full prefab instances
		var movedPartOfPrefabInstance = IsPrefabInstance && !IsOutermostPrefabInstanceRoot && parent is not null && (!parent.IsPrefabInstance || parent.OutermostPrefabInstanceRoot != OutermostPrefabInstanceRoot);
		if ( movedPartOfPrefabInstance )
		{
			if ( IsNestedPrefabInstanceRoot )
			{
				PrefabInstance.ConvertNestedToFullPrefabInstance();
			}
			else
			{
				PrefabInstanceData.ConvertTopLevelNestedToFullPrefabInstances( this );
			}
		}

		var oldParent = _parent;
		oldParent?.RemoveChild( this );

		_parent = parent;

		Assert.True( Scene == _parent.Scene, "Can't parent to a GameObject in a different Scene" );
		_parent.Children.Add( this );

		// Special handling when reparenting part of prefab instances part two
		// need to clear ourselves from the old prefab instances mappings
		if ( movedPartOfPrefabInstance )
		{
			oldParent.OutermostPrefabInstanceRoot.PrefabInstance.RemoveHierarchyFromLookup( this );
		}

		OnParentChanged( oldParent, _parent );
	}

	/// <summary>
	/// Keep network-controlled parts of a proxy transform at their current values.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal void ApplyTransformRestrictions( ref Transform targetValue, bool worldSpace )
	{
		// Avoid resolving the current transform (including its parents) for local writes.
		if ( !IsValid || !IsNetworkRoot || !IsProxy ) return;

		var flags = NetworkFlags;
		if ( (flags & NetworkFlags.NoTransformSync) == NetworkFlags.NoTransformSync ) return;

		var currentValue = worldSpace ? Transform.World : Transform.Local;
		if ( (flags & NetworkFlags.NoPositionSync) == 0 )
			targetValue.Position = currentValue.Position;

		if ( (flags & NetworkFlags.NoRotationSync) == 0 )
			targetValue.Rotation = currentValue.Rotation;

		if ( (flags & NetworkFlags.NoScaleSync) == 0 )
			targetValue.Scale = currentValue.Scale;
	}

	/// <summary>
	/// Can we change our parent to the specified <see cref="GameObject"/>?
	/// </summary>
	/// <param name="newParent">The parent to become a child of.</param>
	/// <returns></returns>
	private bool CanChangeParent( GameObject newParent )
	{
		if ( _net is null )
			return true;

		if ( !Networking.IsHost && !_net.HasControl( Connection.Local ) )
			return false;

		// The host wouldn't do it either, then it's somewhere else for everyone but us
		if ( !Networking.IsHost && !ClientCanNest( newParent, this ) )
		{
			Log.Warning( $"Can't parent {this} to {newParent}: it would be more than {MaxClientDepth} deep" );
			return false;
		}

		if ( newParent._net is null )
			return true;

		return Networking.IsHost || newParent._net.HasControl( Connection.Local );
	}

	private void OnParentChanged( GameObject oldParent, GameObject parent )
	{
		// Clear any local interpolation when our parent changes. This will also call TransformChanged.
		Transform.ClearLocalInterpolation();

		//
		// Tags could have changed: the inherited token caches here and below are stale, and components hear about it
		//
		Tags.MarkDirty();

		//
		// Network owner could have changed
		//
		UpdateNetworkRoot();
		_net?.MarkDirty();

		//
		// We might become (in)active now. oldParent is null during the constructor, we don't want
		// to update enabled status there.
		//
		if ( oldParent is not null && Enabled && oldParent.Active != parent.Active )
		{
			UpdateEnabledStatus();
		}

		//
		// Let components react to this
		//
		if ( Components.Count > 0 )
		{
			var previousParent = oldParent;
			var newParent = parent;
			Components.ForEach( "OnParentChanged", false, c => c.OnParentChangedInternal( previousParent, newParent ) );
		}

		// We should tell our children and they should tell their children, propogate it down
		// as like a OnHierarchyChanged or something
	}

	[ActionGraphInclude( AutoExpand = true )]
	public List<GameObject> Children { get; } = new List<GameObject>();

	/// <summary>
	/// Is this gameobject active. For it to be active, it needs to be enabled, all of its ancestors
	/// need to be enabled, and it needs to be in a scene.
	/// </summary>
	[ActionGraphInclude]
	public bool Active => Enabled && Scene is not null && !IsNetworkCulled && (Parent?.Active ?? true);

	internal void ForEachChild( string name, bool includeDisabled, Action<GameObject> action )
	{
		for ( int i = Children.Count - 1; i >= 0; i-- )
		{
			if ( i >= Children.Count )
				continue;

			var c = Children[i];

			if ( c is null )
			{
				Children.RemoveAt( i );
				continue;
			}

			if ( !includeDisabled && !c.Active )
				continue;

			try
			{
				action( c );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when calling {name} on {c}: {e.Message}" );
			}
		}
	}

	/// <summary>
	/// Should be called whenever we change anything that we suspect might
	/// cause the active status to change on us, or our components. Don't call
	/// this directly. Only call it via SceneUtility.ActivateGameObject( this );
	/// </summary>
	internal void UpdateEnabledStatus()
	{
		using var batch = CallbackBatch.Batch();

		if ( _enabled )
		{
			CreateTaskSource();
		}
		else
		{
			CancelTaskSource();
		}

		Components.ForEach( "UpdateEnabledStatus", true, c => c.UpdateEnabledStatus() );
		ForEachChild( "UpdateEnabledStatus", true, c => c.UpdateEnabledStatus() );
	}

	internal void UpdateNetworkCulledState()
	{
		using var batch = CallbackBatch.Batch();

		Components.ForEach( "UpdateEnabledStatus", true, c => c.UpdateEnabledStatus() );
		ForEachChild( "UpdateEnabledStatus", true, c => c.UpdateNetworkCulledState() );
	}

	/// <summary>
	/// Returns true if the passed in object is a decendant of ours
	/// </summary>
	[ActionGraphInclude, Pure]
	public bool IsDescendant( GameObject decendant )
	{
		return decendant.IsAncestor( this );
	}

	/// <summary>
	/// Returns true if the passed in object is an ancestor
	/// </summary>
	[ActionGraphInclude, Pure]
	public bool IsAncestor( GameObject ancestor )
	{
		if ( ancestor == this ) return true;

		if ( Parent is not null )
		{
			return Parent.IsAncestor( ancestor );
		}

		return false;
	}

	[ActionGraphInclude]
	public void AddSibling( GameObject go, bool before, bool keepWorldPosition = true )
	{
		if ( this is Scene ) throw new InvalidOperationException( "Can't add a sibling to a scene!" );

		go.SetParent( Parent, keepWorldPosition );

		go.Parent.Children.Remove( go );
		var targetIndex = go.Parent.Children.IndexOf( this );
		if ( !before ) targetIndex++;
		go.Parent.Children.Insert( targetIndex, go );
	}

	[ActionGraphInclude]
	public void SetParent( GameObject value, bool keepWorldPosition = true )
	{
		if ( this is Scene ) throw new InvalidOperationException( "Can't set the parent of a scene!" );
		if ( value is null ) value = Scene;

		if ( Parent == value ) return;

		if ( !CanChangeParent( value ) )
			return;

		if ( keepWorldPosition )
		{
			var oldTransform = WorldTransform;
			SetParentInternal( value );
			WorldTransform = oldTransform;
		}
		else
		{
			SetParentInternal( value );
		}

		if ( _net is null )
			return;

		Msg_SetParent( value.Id, keepWorldPosition );
	}

	/// <summary>
	/// Set the parent of this GameObject from a remote change over the network. A client can't nest it too deep, see
	/// <see cref="ClientCanNest"/>. <paramref name="source"/> is null for what the host sent.
	/// </summary>
	internal void SetParentFromNetwork( GameObject value, bool keepWorldPosition = false, Connection source = null )
	{
		if ( this is Scene ) return;

		value ??= Scene;

		if ( _parent == value )
			return;

		if ( source is { IsHost: false } && !ClientCanNest( value, this ) )
		{
			source.WarnDropped( $"parenting {this} would be more than {MaxClientDepth} deep" );
			return;
		}

		if ( keepWorldPosition )
		{
			var oldTransform = WorldTransform;
			SetParentInternal( value ?? Scene );
			_gameTransform.SetWorldInternal( oldTransform );
		}
		else
		{
			SetParentInternal( value ?? Scene );
		}
	}

	/// <summary>
	/// How deep a client can nest objects. Most of what's done to a hierarchy recurses, destroying it included, and
	/// running out of stack takes the whole process down.
	/// </summary>
	internal const int MaxClientDepth = 256;

	/// <summary>
	/// Whether a client can put <paramref name="child"/> and everything under it, or a new object if it's null, under
	/// <paramref name="parent"/>.
	/// </summary>
	internal static bool ClientCanNest( GameObject parent, GameObject child )
	{
		var levels = MaxClientDepth;

		for ( var go = parent; go is not null and not Sandbox.Scene; go = go.Parent )
		{
			if ( --levels == 0 ) return false;
		}

		return child is null || child.FitsIn( levels );
	}

	// Goes no deeper than it's given, so it can't run out of stack itself
	bool FitsIn( int levels )
	{
		if ( levels == 0 ) return false;

		foreach ( var child in Children )
		{
			if ( child is not null && !child.FitsIn( levels - 1 ) ) return false;
		}

		return true;
	}

	IEnumerable<GameObject> GetSiblings()
	{
		if ( Parent is not null )
		{
			return Parent.Children.Where( x => x != this );
		}

		return Enumerable.Empty<GameObject>();
	}

	/// <summary>
	/// The human readable ID is the number in parentheses at the end of the name. (If it exists)
	/// There is no guarantee that this is unique, or sequential.
	/// </summary>
	private int _humanReadableId;

	// Method to update the cached ID whenever Name changes
	private void UpdateHumanReadableId()
	{
		string name = _name;
		int length = name.Length;

		// Quick check if name ends with ')'
		if ( length < 3 || name[length - 1] != ')' )
		{
			_humanReadableId = 0;
			return;
		}

		// Find opening parenthesis by scanning backward
		int openParenIndex = -1;
		for ( int i = length - 2; i >= 0; i-- )
		{
			if ( name[i] == '(' )
			{
				openParenIndex = i;
				break;
			}
		}

		if ( openParenIndex < 0 || openParenIndex == length - 2 )
		{
			_humanReadableId = 0;
			return;
		}

		// Parse number manually without substring allocation
		int result = 0;
		for ( int i = openParenIndex + 1; i < length - 1; i++ )
		{
			char c = name[i];
			if ( c < '0' || c > '9' )
			{
				_humanReadableId = 0;
				return; // Not a valid number
			}

			result = result * 10 + (c - '0');
		}

		_humanReadableId = result;
	}

	public void MakeNameUnique()
	{
		if ( Parent is null ) return;
		// If we are not in editor let's not do this if we have a lot of siblings as it becomes fairly expensive
		if ( Parent.Children.Count > 100 && !Scene.IsEditor ) return;

		// Extract base name first
		string baseName = Name;
		int parenIndex = baseName.LastIndexOf( '(' );
		if ( parenIndex > 0 && baseName.EndsWith( ')' ) )
		{
			baseName = baseName.Substring( 0, parenIndex ).TrimEnd();
		}

		// Single pass through siblings to check for duplicates and find highest number
		int highestNumber = 0;
		bool foundDuplicate = false;

		foreach ( var sibling in Parent.Children )
		{
			if ( sibling == this ) continue;

			// Check if sibling name starts with our base name
			if ( sibling.Name.StartsWith( baseName, StringComparison.Ordinal ) )
			{
				if ( sibling.Name.StartsWith( $"{baseName} (" ) && sibling.Name[^1] == ')' )
				{
					// Sibling has the same base name and a number in parentheses
					int siblingNumber = sibling._humanReadableId;
					if ( siblingNumber == _humanReadableId )
					{
						foundDuplicate = true;
					}
					if ( siblingNumber > highestNumber )
					{
						highestNumber = siblingNumber;
					}
				}
				else if ( sibling.Name == baseName )
				{
					// Exact match without parentheses
					foundDuplicate = true;
				}
			}
		}

		if ( !foundDuplicate )
		{
			// No duplicates found, keep original name
			return;
		}

		// Create new name with next available number
		Name = $"{baseName} ({highestNumber + 1})";
	}

	/// <summary>
	/// Returns this object and its descendants in depth-first order, optionally skipping disabled subtrees.
	/// </summary>
	/// <remarks>
	/// Descendants are snapshotted after yielding this object.
	/// </remarks>
	[ActionGraphInclude, Pure]
	public IEnumerable<GameObject> GetAllObjects( bool enabled )
	{
		if ( enabled && !Enabled )
			yield break;

		yield return this;

		if ( Children.Count == 0 )
			yield break;

		var snapshot = new List<GameObject>( Children.Count );
		Stack<(GameObject Parent, int ChildIndex)> parents = null;
		var parent = this;
		var childIndex = 0;

		while ( true )
		{
			if ( childIndex < parent.Children.Count )
			{
				var child = parent.Children[childIndex++];
				if ( child is null || (enabled && !child.Enabled) )
					continue;

				snapshot.Add( child );
				if ( child.Children.Count == 0 )
					continue;

				parents ??= new();
				parents.Push( (parent, childIndex) );
				parent = child;
				childIndex = 0;
			}
			else
			{
				if ( parents is null || !parents.TryPop( out var previous ) )
					break;

				parent = previous.Parent;
				childIndex = previous.ChildIndex;
			}
		}

		foreach ( var child in snapshot )
		{
			yield return child;
		}
	}

	[Obsolete( "EditLog is obsolete use Scene.Editor.UndoScope or Scene.Editor.AddUndo instead." )]
	public virtual void EditLog( string name, object source )
	{
	}

	/// <summary>
	/// This is slow, and somewhat innacurate. Don't call it every frame!
	/// </summary>
	[ActionGraphInclude, Pure]
	public BBox GetBounds()
	{
		BBox? result = null;

		Components.ExecuteEnabledInSelfAndDescendants<Component.IHasBounds, BBox?>( ref result, static ( Component.IHasBounds x, ref BBox? boundsSoFar ) =>
		{
			var bounds = x is Component c
				? x.LocalBounds.Transform( c.WorldTransform )
				: x.LocalBounds;

			// Unbounded contributors (e.g. procedural meshes without Bounds report ±float.MaxValue)
			// would turn the whole result into NaN/infinity, so leave them out
			if ( !bounds.Size.IsFinite )
				return;

			boundsSoFar = boundsSoFar.HasValue
				? boundsSoFar.Value.AddBBox( bounds )
				: bounds;
		} );

		return result ?? BBox.FromPositionAndSize( WorldPosition );
	}

	/// <summary>
	/// This is slow, and somewhat innacurate. Don't call it every frame!
	/// </summary>
	[ActionGraphInclude, Pure]
	public BBox GetLocalBounds()
	{
		var result = BBox.FromPositionAndSize( Vector3.Zero );

		Components.ExecuteEnabledInSelfAndDescendants<Component.IHasBounds>( x =>
		{
			// This is wrong for CHILDREN!
			result = result.AddBBox( x.LocalBounds );
		} );

		return result;
	}

	/// <summary>
	/// Get the GameObject after us,
	/// </summary>
	[ActionGraphInclude, Pure]
	public GameObject GetNextSibling( bool enabledOnly )
	{
		if ( Parent is null ) return null;
		var myIndex = Parent.Children.IndexOf( this );
		if ( myIndex < 0 ) return null;

		for ( int i = myIndex + 1; i < Parent.Children.Count; i++ )
		{
			if ( Parent.Children[i] is null ) continue;
			if ( enabledOnly && !Parent.Children[i].Enabled ) continue;
			return Parent.Children[i];
		}

		return null;
	}

	internal void OnComponentAdded( Component component )
	{
		if ( component is Component.INetworkVisible netVisible )
		{
			NetworkVisibility = netVisible;
		}

		Scene?.Directory?.Add( component );
		ClearInternalCache();
	}

	internal void OnComponentRemoved( Component component )
	{
		if ( component == NetworkVisibility )
		{
			NetworkVisibility = null;
		}

		Scene?.Directory?.Remove( component );
		ClearInternalCache();
	}

	/// <summary>
	/// Internal stuff only
	/// </summary>
	internal virtual void OnHotload()
	{
		ClearInternalCache();

		Components.OnHotload();
	}


	internal void ClearInternalCache()
	{
		handleBuilt = false;
	}

	private DebugOverlaySystem _debugOverlaySytem;

	/// <summary>
	/// Allows drawing of temporary debug shapes and text in the scene
	/// </summary>
	public DebugOverlaySystem DebugOverlay => _debugOverlaySytem ??= DebugOverlaySystem.Get( Scene );
}
