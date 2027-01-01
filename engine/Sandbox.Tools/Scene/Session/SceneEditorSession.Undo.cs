using Sandbox.Helpers;
using Sandbox.Utility;
using System;
using System.Text.Json.Nodes;

namespace Editor;

public partial class SceneEditorSession
{
	public UndoSystem UndoSystem { get; } = new UndoSystem();

	internal SceneUndoSnapshot LastUndoSnapshot { get; set; }
	internal bool IsUndoScopeOpen => LastUndoSnapshot is { IsOpen: true };

	bool _suppressUndoSounds = false;

	private void InitUndo()
	{
		UndoSystem.Initialize();

		// annoy everyone as much as possible
		UndoSystem.OnUndo = ( x ) =>
		{
			if ( x.ChangesDocument ) HasUnsavedChanges = true;
		};

		UndoSystem.OnRedo = ( x ) =>
		{
			if ( x.ChangesDocument ) HasUnsavedChanges = true;
		};
	}

	/// <summary>
	/// Temporarily disables undo/redo sounds.
	/// </summary>
	public IDisposable SuppressUndoSounds()
	{
		var previous = _suppressUndoSounds;
		_suppressUndoSounds = true;
		return DisposeAction.Create( () => _suppressUndoSounds = previous );
	}

	/// <summary>
	/// Take a full scene snapshot for the undo system. This is usually a last resort, if you can't do anything more incremental.
	/// </summary>
	[Obsolete( "Manual full scene undo snapshots are no longer working use UndoScope or AddUndo" )]
	public void FullUndoSnapshot( string title )
	{
	}

	/// <summary>
	/// Push the current selection into the undo system
	/// </summary>
	[Obsolete( "Manual selections snapshots are no longer working use UndoScope or AddUndo" )]
	public void PushUndoSelection()
	{
	}

	[Obsolete( "EditLog is no longer working use UndoScope or AddUndo" )]
	void Scene.ISceneEditorSession.OnEditLog( string name, object source )
	{
	}

	public void AddUndo( string name, Action undo, Action redo )
	{
		UndoSystem.Insert( name, undo, redo );
	}

	/// <summary>
	/// Add an undo step for a change already made to a component without an undo scope, which would copy all of it. Marks the
	/// scene as edited, and keeps the change when the component is in a prefab instance and the prefab changes.
	/// </summary>
	public void AddUndo( string name, Component component, Action undo, Action redo )
	{
		var scene = component.Scene;
		var id = component.Id;

		void Changed()
		{
			HasUnsavedChanges = true;

			// It may have been deleted and brought back since
			if ( scene.IsValid() && scene.Directory.FindComponentByGuid( id ) is { IsValid: true } found )
				SceneUndoSnapshot.RefreshPrefabPatches( found );
		}

		UndoSystem.Insert( name, () => { undo(); Changed(); }, () => { redo(); Changed(); } );
		Changed();
	}

	public ISceneUndoScope UndoScope( string name )
	{
		return new SceneUndoScope( this, name );
	}

	/// <summary>
	/// Cancels any open undo scopes, because we don't want the most
	/// recent change to appear in the undo stack.
	/// </summary>
	public void CancelUndoScope()
	{
		LastUndoSnapshot?.Cancel();
	}

	internal void SucceedUndoRedo()
	{
		if ( !_suppressUndoSounds && EditorPreferences.UndoSounds )
		{
			EditorUtility.PlayRawSound( "sounds/editor/success.wav" );
		}
	}

	internal void FailUndoRedo()
	{
		if ( !_suppressUndoSounds && EditorPreferences.UndoSounds )
		{
			EditorUtility.PlayRawSound( "sounds/editor/fail.wav" );
		}
	}
}

internal sealed class SceneUndoSnapshot : IDisposable
{
	sealed record ScopeSnapshot( JsonObject Scene, SelectionSnapshot Selection, ComponentSnapshot ComponentSnapshot, GameObjectSnapshot GameObjectSnapshot )
	{
		public bool Equals( ScopeSnapshot other )
		{
			if ( other == null )
				return false;
			if ( Scene == other.Scene &&
				Selection == other.Selection &&
				ComponentSnapshot == other.ComponentSnapshot &&
				GameObjectSnapshot == other.GameObjectSnapshot )
			{
				return true;
			}
			return false;
		}

		public override int GetHashCode()
		{
			return HashCode.Combine( Scene, Selection, ComponentSnapshot, GameObjectSnapshot );
		}
	}

	sealed record SelectionSnapshot
	{
		public readonly GameObjectReference[] SelectedGoRefs;
		public readonly ComponentReference[] SelectedComponentRefs;

		public struct ObjectReference
		{
			public Type Type;
			public JsonNode Node;
		}

		public readonly ObjectReference[] SelectedObjectRefs;
		private readonly SceneEditorSession _session;

		public SelectionSnapshot( SceneEditorSession session )
		{
			_session = session;

			SelectedGoRefs = _session.Selection.OfType<GameObject>().Select( GameObjectReference.FromInstance ).ToArray();
			SelectedComponentRefs = _session.Selection.OfType<Component>().Select( ComponentReference.FromInstance ).ToArray();
			SelectedObjectRefs = _session.Selection
				.Where( x => x is not GameObject and not Component and not null )
				.Select( x => new ObjectReference { Type = x.GetType(), Node = Json.ToNode( x ) } )
				.ToArray();
		}

		public void Restore( Scene scene )
		{
			_session.Selection.Clear();
			foreach ( var goRef in SelectedGoRefs )
			{
				var go = goRef.Resolve( scene, true );
				if ( go.IsValid() )
				{
					_session.Selection.Add( go );
				}
			}

			foreach ( var compRef in SelectedComponentRefs )
			{
				var comp = compRef.Resolve( scene );
				if ( comp.IsValid() )
				{
					_session.Selection.Add( comp );
				}
			}

			// We have not garantuee those are still exist and are valid but we try
			foreach ( var objRef in SelectedObjectRefs )
			{
				var obj = Json.FromNode( objRef.Node, objRef.Type );
				if ( obj is IValid x && !x.IsValid() )
				{
					continue;
				}
				_session.Selection.Add( obj );
			}
		}

		public bool Equals( SelectionSnapshot other )
		{
			if ( other == null )
				return false;

			if ( SelectedGoRefs.Select( x => x.GameObjectId ).SequenceEqual( other.SelectedGoRefs.Select( x => x.GameObjectId ) ) &&
				SelectedComponentRefs.Select( x => x.GameObjectId ).SequenceEqual( other.SelectedComponentRefs.Select( x => x.GameObjectId ) ) &&
				SelectedObjectRefs.SequenceEqual( other.SelectedObjectRefs ) )
			{
				return true;
			}

			return false;
		}

		public override int GetHashCode()
		{
			return HashCode.Combine( SelectedGoRefs, SelectedComponentRefs, SelectedObjectRefs );
		}
	}

	sealed record ComponentSnapshot
	{
		public readonly JsonNode[] State;
		public readonly ComponentReference[] ComponentRefs;

		public ComponentSnapshot( IEnumerable<Component> components )
		{
			ComponentRefs = components.Select( ComponentReference.FromInstance ).ToArray();

			var serializeOptions = new GameObject.SerializeOptions { };
			State = components.Select( comp =>
			{
				using var blobs = BlobDataSerializer.Capture();

				var json = comp.Serialize( serializeOptions );
				blobs.SaveTo( json );
				return json;
			} ).ToArray();
		}

		public void Restore( Scene scene )
		{
			for ( int i = 0; i < State.Length; i++ )
			{
				Component comp = null;
				comp = ComponentRefs[i].Resolve( scene );

				if ( comp is null )
				{
					continue;
				}

				comp.Deserialize( State[i].AsObject() );
			}
		}

		public void PostRestore( Scene scene )
		{
			for ( int i = 0; i < ComponentRefs.Length; i++ )
			{
				var comp = ComponentRefs[i].Resolve( scene );
				if ( !comp.IsValid() )
					continue;

				using var blobs = BlobDataSerializer.LoadFrom( State[i] );
				comp.PostDeserialize();
			}
		}

		public bool Equals( ComponentSnapshot other )
		{
			if ( other == null )
				return false;
			if ( State == other.State &&
				ComponentRefs.Select( x => x.ComponentId ).SequenceEqual( other.ComponentRefs.Select( x => x.ComponentId ) ) )
			{
				return true;
			}
			return false;
		}

		public override int GetHashCode()
		{
			return HashCode.Combine( State, ComponentRefs );
		}
	}

	sealed record GameObjectSnapshot
	{
		public readonly List<JsonObject> State;
		public readonly List<GameObjectReference> GameObjectRefs;
		public readonly List<GameObjectReference> GameObjectNextSiblingRefs;
		public readonly List<GameObjectReference> GameObjectParentRefs;
		private readonly Dictionary<Guid, PrefabInstanceData.OwnershipSnapshot> PrefabOwnership = new();

		private void CapturePrefabOwnership( GameObject go )
		{
			if ( go.IsPrefabInstanceRoot && !PrefabOwnership.ContainsKey( go.Id ) )
				PrefabOwnership.Add( go.Id, go.PrefabInstance.CaptureOwnership() );
		}

		public GameObjectSnapshot( Dictionary<GameObject, GameObjectUndoFlags> gameObjects )
		{
			var goCount = gameObjects.Count;
			GameObjectRefs = new( goCount );
			State = new( goCount );
			GameObjectNextSiblingRefs = new( goCount );
			GameObjectParentRefs = new( goCount );

			foreach ( var (go, flags) in gameObjects )
			{
				if ( !go.IsValid() )
				{
					Log.Info( $"Undo GameObjectSnapshot: GameObject queued for snapshot is not valid" );
					continue;
				}
				var serializeOptions = new GameObject.SerializeOptions
				{
					IgnoreChildren = !flags.HasFlag( GameObjectUndoFlags.Children ),
					IgnoreComponents = !flags.HasFlag( GameObjectUndoFlags.Components ),
					SerializeForUndo = true
				};

				using var blobs = BlobDataSerializer.Capture();

				var json = go.Serialize( serializeOptions );
				if ( json is null )
					continue;

				blobs.SaveTo( json );
				if ( serializeOptions.IgnoreChildren )
				{
					// Reparenting can detach nested roots and remove mappings from their old owners.
					for ( var ancestor = go.Parent; ancestor.IsValid(); ancestor = ancestor.Parent )
						CapturePrefabOwnership( ancestor );
					foreach ( var descendant in go.GetAllObjects( false ) )
						CapturePrefabOwnership( descendant );
				}
				GameObjectRefs.Add( GameObjectReference.FromInstance( go ) );
				State.Add( json );
				GameObjectNextSiblingRefs.Add( go.GetNextSibling( false ).IsValid() ? GameObjectReference.FromInstance( go.GetNextSibling( false ) ) : GameObjectReference.FromId( Guid.Empty ) );
				GameObjectParentRefs.Add( go.Parent.IsValid() ? GameObjectReference.FromInstance( go.Parent ) : GameObjectReference.FromId( Guid.Empty ) );
			}
		}

		public void Restore( Scene scene, HashSet<GameObjectReference> createdGos = null )
		{
			for ( int i = 0; i < State.Count; i++ )
			{
				GameObject go = null;
				if ( createdGos is not null && createdGos.Contains( GameObjectRefs[i] ) )
				{
					go = new GameObject();
					// just need the id for now to ensure references are resolved when doing full deserialize later
					go.DeserializeId( State[i] );
				}
				else
				{
					go = GameObjectRefs[i].Resolve( scene );
				}

				if ( go is null )
				{
					continue;
				}
			}
		}

		public void PostRestore( Scene scene, BlobDataSerializer.BlobContext blobs )
		{
			// second pass fully desiarizes and restores hierachy
			for ( int i = 0; i < State.Count; i++ )
			{
				GameObject go = GameObjectRefs[i].Resolve( scene );

				if ( go is null )
				{
					continue;
				}

				// Merge blobs into the shared context - component PostDeserialize is deferred to the
				// batch flush, so a per-object context would be gone before its blob data (eg. mesh) is read.
				blobs.LoadFrom( State[i] );
				go.Deserialize( State[i], new GameObject.DeserializeOptions { IsRefreshing = true } );
			}

			RestoreHierachy( scene );
			foreach ( var (id, ownership) in PrefabOwnership )
			{
				var root = scene.Directory.FindByGuid( id );
				if ( root.IsValid() ) ownership.Restore( root );
			}
		}

		private void RestoreHierachy( Scene scene )
		{
			// You could probably also sort the siblings in a smart way, but we will just brought force it in n^2
			for ( int j = 0; j < State.Count; j++ )
			{
				for ( int i = 0; i < State.Count; i++ )
				{
					GameObject go = GameObjectRefs[i].Resolve( scene );

					if ( go is null )
					{
						continue;
					}

					// restore position in scene hierachy
					var prevSibling = GameObjectNextSiblingRefs[i].Resolve( scene );
					var parent = GameObjectParentRefs[i].Resolve( scene );
					if ( prevSibling is not null )
					{
						prevSibling.AddSibling( go, true, false );
					}
					else if ( parent is not null )
					{
						go.SetParent( parent, false );
					}
					else
					{
						go.SetParent( scene );
					}
				}
			}
		}

		public bool Equals( GameObjectSnapshot other )
		{
			if ( other == null )
				return false;

			if ( State == other.State &&
				GameObjectRefs.Select( x => x.GameObjectId ).SequenceEqual( other.GameObjectRefs.Select( x => x.GameObjectId ) ) &&
				GameObjectNextSiblingRefs.Select( x => x.GameObjectId ).SequenceEqual( other.GameObjectNextSiblingRefs.Select( x => x.GameObjectId ) ) &&
				GameObjectParentRefs.Select( x => x.GameObjectId ).SequenceEqual( other.GameObjectParentRefs.Select( x => x.GameObjectId ) ) )
			{
				return true;
			}
			return false;
		}

		public override int GetHashCode()
		{
			return HashCode.Combine( State, GameObjectNextSiblingRefs, GameObjectParentRefs );
		}
	}

	private readonly SceneEditorSession _session;
	private readonly string _name;

	private ScopeSnapshot _initialState;

	private HashSet<GameObject> _createdGameObjects = new();

	private HashSet<Component> _createdComponents = new();

	private Dictionary<GameObject, GameObjectUndoFlags> _initalCapturedGameObjects = new();

	private HashSet<Component> _initialCapturedComponents = new();

	private Dictionary<GameObject, GameObjectReference> _destroyedGameObjects { get; } = new();

	private Dictionary<Component, ComponentReference> _destroyedComponents { get; } = new();

	private readonly HashSet<Guid> _prefabRootsToRefresh = new();
	private readonly HashSet<Guid> _instancesToRefresh = new();
	private readonly SceneInstanceState _initialInstanceState;

	private void TrackPrefabRoot( GameObject go )
	{
		if ( !go.IsValid() ) return;
		if ( go.IsPrefabInstance )
			_prefabRootsToRefresh.Add( go.OutermostPrefabInstanceRoot.Id );
		if ( go.Parent.IsValid() && go.Parent.IsPrefabInstance )
			_prefabRootsToRefresh.Add( go.Parent.OutermostPrefabInstanceRoot.Id );
	}

	// changedComponents is set when the scope only changed properties of those components; each root then diffs just its own.
	private static void RefreshPrefabPatches( Scene scene, IEnumerable<Guid> rootIds, Guid[] changedComponents )
	{
		foreach ( var id in rootIds )
		{
			var root = scene.Directory.FindByGuid( id );
			if ( !root.IsValid() || !root.IsOutermostPrefabInstanceRoot ) continue;

			var components = changedComponents?
				.Select( scene.Directory.FindComponentByGuid )
				.Where( c => c.IsValid() && c.GameObject.IsPrefabInstance && c.GameObject.OutermostPrefabInstanceRoot == root )
				.ToArray();

			if ( components is { Length: > 0 } )
				root.PrefabInstance.RefreshPatch( components );
			else
				root.PrefabInstance.RefreshPatch();
		}
	}

	/// <summary>Updates the patches of the prefab instances a changed component is in.</summary>
	internal static void RefreshPrefabPatches( Component component )
	{
		using var sceneScope = component.Scene.Push();

		var go = component.GameObject;
		if ( !go.IsPrefabInstance ) return;

		var root = go.OutermostPrefabInstanceRoot;
		root.PrefabInstance.RefreshPatch( [component] );

		// All of an instance added inside another is in the outer one's patch
		while ( root.Parent.IsValid() && root.Parent.IsPrefabInstance )
		{
			root = root.Parent.OutermostPrefabInstanceRoot;
			root.PrefabInstance.RefreshPatch();
		}
	}

	private bool _captureDestructions = false;

	private bool _captureComponentCreations = false;

	private bool _captureGameObjectCreations = false;

	private bool _captureSelections = false;

	private bool _captureComponentChanges => _initialCapturedComponents.Count > 0;

	private bool _captureGameObjectChanges => _initalCapturedGameObjects.Count > 0;

	internal SceneUndoSnapshot( SceneUndoScope builder )
	{
		_session = builder.Session;

		using var sceneScope = _session.Scene.Push();

		_name = builder.Name;

		// resolve builder contents
		foreach ( var (gos, flags) in builder.CapturedGameObjects )
		{
			foreach ( var go in gos )
			{
				TrackPrefabRoot( go );
				// Keep full snapshots for hierarchy edits; property changes can be captured locally.
				if ( go.IsPrefabInstance && flags.HasFlag( GameObjectUndoFlags.Children ) )
				{
					_initalCapturedGameObjects[go.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
					continue;
				}

				if ( _initalCapturedGameObjects.ContainsKey( go ) )
				{
					_initalCapturedGameObjects[go] |= flags;
				}
				else
				{
					_initalCapturedGameObjects[go] = flags;
				}
			}
		}


		foreach ( var destroyedGo in builder.DestroyedGameObjects )
		{
			TrackPrefabRoot( destroyedGo );
			// if destroyed go is part of prefab we need to update it's instance cache
			if ( destroyedGo.IsPrefabInstance && !destroyedGo.IsOutermostPrefabInstanceRoot )
			{
				_initalCapturedGameObjects[destroyedGo.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
			}
			// If we delete a nested instance we need to let a potential parent instance know and need to capture it.
			else if ( destroyedGo.IsOutermostPrefabInstanceRoot && destroyedGo.Parent.IsValid() && destroyedGo.Parent.IsPrefabInstance )
			{
				_initalCapturedGameObjects[destroyedGo.Parent.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
			}

			_destroyedGameObjects[destroyedGo] = GameObjectReference.FromInstance( destroyedGo );
		}

		foreach ( var destroyedComp in builder.DestroyedComponents )
		{
			TrackPrefabRoot( destroyedComp.GameObject );
			// if destroyed component is part of prefab we need to update it's instance cache
			if ( destroyedComp.GameObject.IsPrefabInstance )
			{
				_initalCapturedGameObjects[destroyedComp.GameObject.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
			}
			_destroyedComponents[destroyedComp] = ComponentReference.FromInstance( destroyedComp );
		}

		foreach ( var comp in builder.CapturedComponents )
		{
			TrackPrefabRoot( comp.GameObject );

			// only add if parent is not already watched or does not have component flag
			if ( !_initalCapturedGameObjects.ContainsKey( comp.GameObject ) || !_initalCapturedGameObjects[comp.GameObject].Contains( GameObjectUndoFlags.Components ) )
			{
				_initialCapturedComponents.Add( comp );
			}
		}

		_captureDestructions = builder.CaptureDeletions;
		_captureComponentCreations = builder.CaptureComponentCreations;
		_captureGameObjectCreations = builder.CaptureGameObjectCreations;
		_captureSelections = builder.CaptureSelections;

		_initialInstanceState = _session.Scene.InstanceState;
		if ( _captureGameObjectChanges || _captureComponentChanges || _captureDestructions ||
			_captureGameObjectCreations || _captureComponentCreations ||
			_destroyedGameObjects.Count > 0 || _destroyedComponents.Count > 0 )
		{
			// Root properties belong to each copy; only its containing instance shares them.
			var instanceCandidates = _initalCapturedGameObjects
				.Select( x => x.Value == GameObjectUndoFlags.Properties && _session.IsInstance( x.Key ) ? x.Key.Parent : x.Key )
				.Concat( _initialCapturedComponents.Select( x => x.GameObject ) )
				.Concat( builder.DestroyedGameObjects )
				.Concat( builder.DestroyedComponents.Select( x => x.GameObject ) );
			var editedInstances = _session.GetEditedInstances( instanceCandidates );
			foreach ( var root in editedInstances )
				_instancesToRefresh.Add( root.Id );
			if ( _captureGameObjectCreations || _captureComponentCreations )
				editedInstances.UnionWith( editedInstances.SelectMany( x => x.GetAllObjects( false ) ).Where( _session.IsInstance ).ToArray() );
			foreach ( var root in _session.GetAffectedInstances( editedInstances ) )
			{
				if ( _session.Scene.GetInstanceRoot( root.Parent ) is null )
					_initalCapturedGameObjects[root] = GameObjectUndoFlags.All;
			}
		}

		// Undo snapshots

		JsonObject scene = null;
		// if deletion is requested, we need to capture the whole scene
		if ( _captureDestructions )
		{
			using var blobs = BlobDataSerializer.Capture();

			scene = _session.Scene.Serialize();
			blobs.SaveTo( scene );
		}

		SelectionSnapshot selection = null;
		if ( _captureSelections || _captureDestructions )
		{
			selection = new SelectionSnapshot( _session );
		}

		ComponentSnapshot componentSnapshot = null;
		// If deletion was requested we already captured the whole scene, no point in capturing individual components
		if ( !_captureDestructions && _initialCapturedComponents.Count > 0 )
		{
			componentSnapshot = new ComponentSnapshot( _initialCapturedComponents );
		}

		// If deletion was requested we already captured the whole scene, no point in capturing individual Fos
		GameObjectSnapshot gameObjectSnapshot = null;
		if ( !_captureDestructions && _initalCapturedGameObjects.Count > 0 )
		{
			gameObjectSnapshot = new GameObjectSnapshot( _initalCapturedGameObjects );
		}

		_initialState = new ScopeSnapshot( scene, selection, componentSnapshot, gameObjectSnapshot );

		if ( _captureGameObjectCreations )
		{
			_session.Scene.Directory.OnGameObjectAdded += OnGameObjectAdded;
		}
		if ( _captureComponentCreations )
		{
			_session.Scene.Directory.OnComponentAdded += OnComponentAdded;
		}
	}

	private bool _cancelled;
	private bool _alreadyDisposed = false;

	internal bool IsOpen => !_alreadyDisposed;

	public void Cancel()
	{
		_cancelled = true;
	}

	public void Dispose()
	{
		if ( _alreadyDisposed )
			return;

		try
		{
			if ( !_cancelled )
			{
				DisposeInternal();
			}
		}
		finally
		{
			_session?.Scene?.Directory?.OnComponentAdded -= OnComponentAdded;
			_session?.Scene?.Directory?.OnGameObjectAdded -= OnGameObjectAdded;

			_alreadyDisposed = true;
		}
	}

	void DisposeInternal()
	{
		using var sceneScope = _session.Scene.Push();
		foreach ( var root in _session.GetEditedInstances(
			_createdGameObjects.Where( x => x.IsValid() ).Select( x => x.Parent )
				.Concat( _initalCapturedGameObjects.Keys.Where( x => x.IsValid() && !x.IsDestroyed ).Select( x => x.Parent ) )
				.Concat( _createdComponents.Where( x => x.IsValid() ).Select( x => x.GameObject ) ) ) )
			_instancesToRefresh.Add( root.Id );
		try
		{
			_session.Scene.SynchronizeInstances( _instancesToRefresh );
		}
		catch ( Exception e ) when ( e is InvalidOperationException or KeyNotFoundException )
		{
			var createdObjects = _createdGameObjects.Select( GameObjectReference.FromInstance ).ToArray();
			var createdComponents = _createdComponents.Select( ComponentReference.FromInstance ).ToArray();
			RestoreInitialState( createdObjects, createdComponents );
			_initialState.Selection?.Restore( _session.Scene );
			Log.Warning( e.Message );
			return;
		}

		// Redo snapshots

		// we don't capture the scene here again because that is never needed for redo

		SelectionSnapshot selection = null;
		if ( _captureSelections || _captureDestructions )
		{
			selection = new SelectionSnapshot( _session );
		}

		Dictionary<GameObject, GameObjectUndoFlags> disposeWatchedGameObjects = new();

		// add all gos still valid and not destroyed
		foreach ( var (go, flags) in _initalCapturedGameObjects )
		{
			if ( !go.IsValid() || go.IsDestroyed )
			{
				continue;
			}

			TrackPrefabRoot( go );

			if ( !disposeWatchedGameObjects.ContainsKey( go ) )
			{
				disposeWatchedGameObjects.Add( go, flags );
			}
			else
			{
				disposeWatchedGameObjects[go] |= flags;
			}
		}

		// add all created gos
		HashSet<GameObjectReference> createdGameObjectRefs = new();
		foreach ( var go in _createdGameObjects )
		{
			if ( !go.IsValid() || go.IsDestroyed )
			{
				continue;
			}

			TrackPrefabRoot( go );
			// Need to capture the prefab root and only the prefab root if we edited an instance
			if ( go.IsPrefabInstance )
			{
				disposeWatchedGameObjects[go.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
				// If we are a prefabinstanceroot and ahve been added to a prefab we also need to capture the outer prefab
				if ( go.IsOutermostPrefabInstanceRoot && go.Parent.IsValid() && go.Parent.IsPrefabInstance )
				{
					disposeWatchedGameObjects[go.Parent.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
				}
			}
			else
			{
				disposeWatchedGameObjects[go] = GameObjectUndoFlags.All;
			}
			createdGameObjectRefs.Add( GameObjectReference.FromInstance( go ) );
		}

		// for all components that have been created capture their parent go
		HashSet<ComponentReference> createdComponentRefs = new();
		foreach ( var component in _createdComponents )
		{
			if ( !component.IsValid() )
			{
				// can hapen if component was created and immediatly destoryed within undo scope
				continue;
			}

			TrackPrefabRoot( component.GameObject );
			// Need to capture the prefab root and only the prefab root if we edited an instance
			if ( component.GameObject.IsPrefabInstance )
			{
				disposeWatchedGameObjects[component.GameObject.OutermostPrefabInstanceRoot] = GameObjectUndoFlags.All;
			}
			else if ( disposeWatchedGameObjects.ContainsKey( component.GameObject ) )
			{
				disposeWatchedGameObjects[component.GameObject] |= GameObjectUndoFlags.Components;
			}
			else
			{
				disposeWatchedGameObjects[component.GameObject] = GameObjectUndoFlags.Components;
			}
			createdComponentRefs.Add( ComponentReference.FromInstance( component ) );
		}

		HashSet<Component> disposeWatchedComponents = new();
		foreach ( var comp in _initialCapturedComponents )
		{
			if ( !comp.IsValid() )
			{
				continue;
			}

			TrackPrefabRoot( comp.GameObject );
			// only add if parent is not already watched or does not have component flag
			if ( !disposeWatchedGameObjects.TryGetValue( comp.GameObject, out var flags ) || !flags.Contains( GameObjectUndoFlags.Components ) )
			{
				disposeWatchedComponents.Add( comp );
			}
		}

		ComponentSnapshot componentSnapshot = null;
		if ( disposeWatchedComponents.Count > 0 )
		{
			componentSnapshot = new ComponentSnapshot( disposeWatchedComponents );
		}

		GameObjectSnapshot gameObjectSnapshot = null;
		if ( disposeWatchedGameObjects.Count > 0 )
		{
			gameObjectSnapshot = new GameObjectSnapshot( disposeWatchedGameObjects );
		}

		var disposeState = new ScopeSnapshot( null, selection, componentSnapshot, gameObjectSnapshot );

		var destroyedGameObjectRefs = _destroyedGameObjects.Select( x => x.Value ).ToArray();
		var destroyedComponentRefs = _destroyedComponents.Select( x => x.Value ).ToArray();

		var prefabRootsToRefresh = _prefabRootsToRefresh.ToArray();
		// Property-only edits can be diffed per component, unless one sits on an instance added inside another,
		// whose whole data is an added object of the outer patch.
		var changedComponents = !_captureGameObjectChanges && !_captureDestructions && !_captureGameObjectCreations && !_captureComponentCreations
			&& !_initialCapturedComponents.Any( c => c.IsValid() && c.GameObject.IsOutermostPrefabInstanceRoot && c.GameObject.Parent.IsValid() && c.GameObject.Parent.IsPrefabInstance )
			? _initialCapturedComponents.Where( c => c.IsValid() ).Select( c => c.Id ).ToArray()
			: null;
		// Full root snapshots already refreshed their patch during serialization.
		var refreshedRoots = disposeWatchedGameObjects
			.Where( x => x.Key.IsOutermostPrefabInstanceRoot && x.Value.HasFlag( GameObjectUndoFlags.Children ) )
			.Select( x => x.Key.Id );
		RefreshPrefabPatches( _session.Scene, prefabRootsToRefresh.Except( refreshedRoots ), changedComponents );

		// if nothing changed, don't add an undo
		var finalInstanceState = _session.Scene.InstanceState;
		if ( _initialState == disposeState && _initialInstanceState == finalInstanceState )
		{
			return;
		}

		// check if we have non selection changes
		var changesScene = _captureComponentChanges || _captureGameObjectChanges || _captureDestructions || _captureGameObjectCreations || _captureComponentCreations || _initialInstanceState != finalInstanceState;
		if ( changesScene )
		{
			_session.HasUnsavedChanges = true;
		}

		_session.UndoSystem.Insert( _name,
			() =>
			{
				using var sceneScope = _session.Scene.Push();
				RestoreInitialState( createdGameObjectRefs, createdComponentRefs );
				// Full refresh: undo is rare and also folds in edits made outside any undo scope.
				RefreshPrefabPatches( _session.Scene, prefabRootsToRefresh, null );
				_initialState.Selection?.Restore( _session.Scene );
			},
			() =>
			{
				if ( disposeState.Scene != null )
				{
					throw new InvalidOperationException( "Redo should never use scene snapshots." );
				}

				using var sceneScope = _session.Scene.Push();
				_session.Scene.InstanceState = finalInstanceState;

				// Must outlive the callback batch: deferred PostDeserialize reads blob data on flush
				using var blobs = BlobDataSerializer.LoadFromMemory( default );
				using ( CallbackBatch.Isolated() )
				{
					// delete destroyed components
					foreach ( var compRef in destroyedComponentRefs )
					{
						compRef.Resolve( _session.Scene )?.Destroy();
					}

					// delete destroyed gos
					foreach ( var goRef in destroyedGameObjectRefs )
					{
						goRef.Resolve( _session.Scene )?.Destroy();
					}

					// Restore Gos and pass created gos which need to be created first
					disposeState.GameObjectSnapshot?.Restore( _session.Scene, createdGameObjectRefs );
					disposeState.ComponentSnapshot?.Restore( _session.Scene );

					// Do actual deserialization
					disposeState.GameObjectSnapshot?.PostRestore( _session.Scene, blobs );
					disposeState.ComponentSnapshot?.PostRestore( _session.Scene );
				}

				RefreshPrefabPatches( _session.Scene, prefabRootsToRefresh, null );

				// restore selection
				if ( disposeState.Selection != null )
				{
					disposeState.Selection.Restore( _session.Scene );
				}
			}, changesScene );
	}

	/// <summary>Restores the captured state for undo or a rejected recursive instance edit.</summary>
	private void RestoreInitialState( IEnumerable<GameObjectReference> createdObjects, IEnumerable<ComponentReference> createdComponents )
	{
		_session.Scene.InstanceState = _initialInstanceState;
		if ( _initialState.Scene is { } scene )
		{
			_session.Scene.Clear();
			using var blobs = BlobDataSerializer.LoadFrom( scene );
			using ( CallbackBatch.Isolated() )
				_session.Scene.Deserialize( scene );
			_session.Scene.EditorTick( RealTime.Now, RealTime.Delta );
		}
		else
		{
			using var blobs = BlobDataSerializer.LoadFromMemory( default );
			using var batch = CallbackBatch.Isolated();
			_initialState.GameObjectSnapshot?.Restore( _session.Scene );
			_initialState.ComponentSnapshot?.Restore( _session.Scene );
			_initialState.ComponentSnapshot?.PostRestore( _session.Scene );
			_initialState.GameObjectSnapshot?.PostRestore( _session.Scene, blobs );
			// A full hierarchy restore can already have removed these newly created components.
			foreach ( var component in createdComponents )
				_session.Scene.Directory.FindComponentByGuid( component.ComponentId )?.Destroy();
			foreach ( var gameObject in createdObjects )
				gameObject.Resolve( _session.Scene )?.Destroy();
		}
	}

	private void OnComponentAdded( Component comp )
	{
		_createdComponents.Add( comp );
	}

	private void OnGameObjectAdded( GameObject go )
	{
		_createdGameObjects.Add( go );
	}
}

internal class SceneUndoScope : ISceneUndoScope
{
	internal SceneEditorSession Session { get; }
	internal string Name { get; }
	internal bool CaptureSelections { get; private set; }
	internal bool CaptureGameObjectCreations { get; private set; }
	internal bool CaptureComponentCreations { get; private set; }
	internal List<(GameObject[], GameObjectUndoFlags)> CapturedGameObjects { get; } = new();
	internal List<Component> CapturedComponents { get; } = new();
	internal List<GameObject> DestroyedGameObjects { get; } = new();
	internal List<Component> DestroyedComponents { get; } = new();
	internal bool CaptureDeletions => DestroyedGameObjects.Count > 0 || DestroyedComponents.Count > 0;

	public SceneUndoScope( SceneEditorSession session, string name )
	{
		Session = session;
		Name = name;

		// Always capture selections
		// If we ever want to make selections capture optional,
		// it should be opt out (IngoreSelections) rather than opt in.
		CaptureSelections = true;
	}
	public ISceneUndoScope WithGameObjectCreations()
	{
		CaptureGameObjectCreations = true;
		return this;
	}
	public ISceneUndoScope WithGameObjectDestructions( IEnumerable<GameObject> gameObjects )
	{
		DestroyedGameObjects.AddRange( gameObjects );
		return this;
	}
	public ISceneUndoScope WithGameObjectDestructions( GameObject gameObject )
	{
		DestroyedGameObjects.Add( gameObject );
		return this;
	}
	public ISceneUndoScope WithGameObjectChanges( IEnumerable<GameObject> objects, GameObjectUndoFlags flags )
	{
		CapturedGameObjects.Add( (objects.ToArray(), flags) );
		return this;
	}
	public ISceneUndoScope WithGameObjectChanges( GameObject gameObject, GameObjectUndoFlags flags )
	{
		CapturedGameObjects.Add( (new[] { gameObject }, flags) );
		return this;
	}
	public ISceneUndoScope WithComponentCreations()
	{
		CaptureComponentCreations = true;
		return this;
	}
	public ISceneUndoScope WithComponentDestructions( IEnumerable<Component> components )
	{
		DestroyedComponents.AddRange( components );
		return this;
	}
	public ISceneUndoScope WithComponentDestructions( Component component )
	{
		DestroyedComponents.Add( component );
		return this;
	}
	public ISceneUndoScope WithComponentChanges( IEnumerable<Component> components )
	{
		foreach ( var comp in components )
		{
			CapturedComponents.Add( comp );
		}
		return this;
	}
	public ISceneUndoScope WithComponentChanges( Component component )
	{
		CapturedComponents.Add( component );
		return this;
	}
	public IDisposable Push()
	{
		return Session.LastUndoSnapshot = new SceneUndoSnapshot( this );
	}
}
