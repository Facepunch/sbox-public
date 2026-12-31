using System;

namespace Editor;

public partial class SceneEditorSession
{
	Guid _editingInstance;

	/// <summary>The scene-local instance currently open for editing in the viewport.</summary>
	public GameObject EditingInstance
	{
		get
		{
			if ( _editingInstance == Guid.Empty ) return null;
			var root = Scene.Directory.FindByGuid( _editingInstance );
			return IsInstance( root ) ? root : null;
		}
		set => _editingInstance = IsInstance( value ) ? value.Id : Guid.Empty;
	}

	GameObject Scene.ISceneEditorSession.EditingInstance => EditingInstance;

	/// <summary>Whether an object is a scene-local instance root.</summary>
	public bool IsInstance( GameObject gameObject ) =>
		gameObject.IsValid() && !gameObject.IsDestroyed && gameObject.Scene == Scene &&
		Scene.InstanceState.Instances.ContainsKey( gameObject.Id );

	/// <summary>Groups the selection into a linked instance without creating an asset.</summary>
	public GameObject CreateInstance()
	{
		if ( IsPrefabSession || IsPlaying ) return null;
		var objects = SelectedRoots();
		if ( objects.Length == 0 || (objects.Length == 1 && IsInstance( objects[0] )) ) return null;
		if ( objects.Any( x => x.Parent.IsValid() && x.Parent.IsPrefabInstance ) )
		{
			Log.Warning( "Unlink the containing prefab before creating a scene instance inside it." );
			return null;
		}

		using var sceneScope = Scene.Push();
		using var undo = UndoScope( "Create Instance" )
			.WithGameObjectChanges( objects, GameObjectUndoFlags.Properties )
			.WithGameObjectCreations().Push();

		var root = CreateInstanceRoot( objects );
		Selection.Clear();
		Selection.Add( root );
		return root;
	}

	GameObject[] SelectedRoots()
	{
		var selected = Selection.OfType<GameObject>().Where( x => x != Scene && x.IsValid() ).ToArray();
		return selected.Where( x => !selected.Any( other => other != x && x.IsAncestor( other ) ) ).ToArray();
	}

	GameObject CreateInstanceRoot( GameObject[] objects )
	{
		var first = objects[0];
		var root = new GameObject( first.Parent, true, "Instance" );
		root.WorldTransform = objects.Length == 1
			? first.WorldTransform
			: new Transform( BBox.FromBoxes( objects.Select( x => x.GetBounds() ) ).Center );
		first.AddSibling( root, false );
		foreach ( var gameObject in objects )
			gameObject.SetParent( root, true );
		Scene.CreateInstance( root );
		root.MakeNameUnique();
		return root;
	}

	/// <summary>Replace the other selected objects with linked copies of the first, retaining each placement.</summary>
	public void ReplaceObjectsWithInstances()
	{
		if ( IsPrefabSession || IsPlaying ) return;
		var objects = SelectedRoots();
		if ( objects.Length < 2 ) return;

		if ( objects.Any( x => x.Parent.IsPrefabInstance || Scene.GetInstanceRoot( x.Parent ) is not null ) )
		{
			Log.Warning( "Cannot replace objects inside a prefab or instance. Select the containing root or unlink it first." );
			return;
		}

		using var sceneScope = Scene.Push();
		using var undo = UndoScope( "Replace Objects With Instances" )
			.WithGameObjectDestructions( objects.Skip( 1 ) )
			.WithGameObjectCreations().Push();

		var root = IsInstance( objects[0] ) ? objects[0] : CreateInstanceRoot( [objects[0]] );
		Selection.Clear();
		Selection.Add( root );
		foreach ( var target in objects.Skip( 1 ) )
		{
			var copy = root.Clone( target.WorldTransform, target.Parent, target.Enabled, target.Name );

			// Clone inherits the source scale. Replacement keeps the target's exact placement.
			copy.WorldTransform = target.WorldTransform;
			target.AddSibling( copy, false );
			target.Destroy();
			Selection.Add( copy );
		}
	}

	/// <summary>Move the shared origin in definition space without moving the contents of any copy.</summary>
	public void SetInstanceOrigin( GameObject root, Vector3 position )
	{
		if ( !IsInstance( root ) || IsPlaying ) return;
		var offset = root.WorldTransform.PointToLocal( position );
		if ( offset.AlmostEqual( Vector3.Zero ) ) return;

		var instances = Scene.InstanceState.Instances;
		var source = instances[root.Id].Source;
		var copies = instances.Where( pair => pair.Value.Source == source )
			.Select( pair => Scene.Directory.FindByGuid( pair.Key ) ).Where( IsInstance ).ToArray();

		using var undo = UndoScope( "Set Instance Origin" ).WithGameObjectChanges( copies, GameObjectUndoFlags.All ).Push();
		foreach ( var copy in copies )
		{
			copy.WorldPosition = copy.WorldTransform.PointToWorld( offset );
			foreach ( var child in copy.Children ) child.LocalPosition -= offset;
		}
	}

	/// <summary>Gives one copy its own shared definition.</summary>
	public void MakeInstanceUnique( GameObject root )
	{
		if ( !IsInstance( root ) ) return;
		using var sceneScope = Scene.Push();
		using var undo = UndoScope( "Make Instance Unique" )
			.WithGameObjectChanges( root, GameObjectUndoFlags.All ).Push();
		Scene.CreateInstance( root );
	}

	/// <summary>Removes the link while keeping the group and its contents.</summary>
	public void UnlinkInstance( GameObject root )
	{
		if ( !IsInstance( root ) ) return;
		using var undo = UndoScope( "Unlink Instance" )
			.WithGameObjectChanges( root, GameObjectUndoFlags.All ).Push();
		Scene.UnlinkInstance( root );
	}

	/// <summary>Finds the instance definitions directly touched by an edit.</summary>
	internal HashSet<GameObject> GetEditedInstances( IEnumerable<GameObject> objects )
	{
		if ( Scene.InstanceState.Instances.IsEmpty ) return [];
		var roots = new HashSet<GameObject>();
		foreach ( var gameObject in objects )
		{
			for ( var current = gameObject; current.IsValid() && current != Scene; current = current.Parent )
			{
				if ( IsInstance( current ) ) roots.Add( current );
			}
		}
		return roots;
	}

	/// <summary>Finds linked copies that must participate in the same undo operation.</summary>
	internal IEnumerable<GameObject> GetAffectedInstances( IEnumerable<GameObject> roots )
	{
		var sources = Scene.DependentInstanceSources(
			roots.Select( x => Scene.InstanceState.Instances[x.Id].Source ) );
		return Scene.InstanceState.Instances
			.Where( x => sources.Contains( x.Value.Source ) )
			.Select( x => Scene.Directory.FindByGuid( x.Key ) )
			.Where( x => x.IsValid() );
	}

	/// <summary>Unlinks a component-free instance and dissolves its grouping object.</summary>
	public void UngroupInstance( GameObject root )
	{
		if ( !IsInstance( root ) || root.Components.Count != 0 ) return;
		var children = root.Children.ToArray();
		using var sceneScope = Scene.Push();
		using var undo = UndoScope( "Ungroup Instance" )
			.WithGameObjectChanges( children, GameObjectUndoFlags.Properties )
			.WithGameObjectDestructions( root ).Push();
		Scene.UnlinkInstance( root );
		foreach ( var child in children )
			root.AddSibling( child, true );
		root.Destroy();
		Selection.Clear();
		foreach ( var child in children )
			Selection.Add( child );
	}
}
