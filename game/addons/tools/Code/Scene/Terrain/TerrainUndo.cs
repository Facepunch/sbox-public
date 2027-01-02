using Sandbox.Clutter;

namespace Editor.TerrainEditor;

/// <summary>
/// Undo steps for a terrain's maps and materials. The maps' arrays are replaced when the terrain's file reloads after a
/// save, and the component when its object is deleted and brought back, so a step looks both up when it runs.
/// </summary>
sealed class TerrainUndo
{
	readonly Scene _scene;
	readonly Guid _id;
	Terrain _terrain;

	TerrainUndo( Terrain terrain )
	{
		_scene = terrain.Scene;
		_id = terrain.Id;
		_terrain = terrain;
	}

	Terrain Find()
	{
		if ( !_terrain.IsValid() ) _terrain = _scene?.Directory.FindComponentByGuid( _id ) as Terrain;
		return _terrain.IsValid() && _terrain.Storage is not null ? _terrain : null;
	}

	static void Insert( Terrain terrain, string title, Action<Terrain> undo, Action<Terrain> redo )
	{
		var step = new TerrainUndo( terrain );
		var session = SceneEditorSession.Resolve( terrain.Scene ) ?? SceneEditorSession.Active;

		Action Run( Action<Terrain> action ) => () => { if ( step.Find() is { } found ) action( found ); };
		session?.AddUndo( title, terrain, Run( undo ), Run( redo ) );
	}

	/// <summary>
	/// Read back texels edited on the GPU, so they're saved and collide, as one undo step.
	/// </summary>
	public static void Commit( Terrain terrain, string title, Terrain.SyncFlags flags, RectInt region )
	{
		if ( region.Width <= 0 || region.Height <= 0 ) return;

		var before = new State( terrain.Storage, flags );
		terrain.SyncCPUTexture( flags, region );
		var after = new State( terrain.Storage, flags );
		if ( after.Changed( before ) is not { Width: 0 } ) Insert( terrain, title, before, after, region );
	}

	// A step that puts a terrain back as it was. The part that it edited is all there is to show, if that's known and still in the same place
	static void Insert( Terrain terrain, string title, State before, State after, RectInt? edited = null, TerrainPresetClutter.Change clutter = null )
	{
		Insert( terrain, title, x =>
		{
			if ( before.Restore( x, after, edited ) ) clutter?.Undo( x );
			else WarnChanged( title );
		}, x =>
		{
			if ( after.Restore( x, before, edited ) ) clutter?.Redo( x );
			else WarnChanged( title );
		} );
	}

	static void WarnChanged( string title ) =>
		Log.Warning( $"Can't undo or redo {title}: the terrain has changed since then in a way that would be lost, or some of its ground is missing." );

	/// <summary>
	/// Whether a terrain's ground can be edited. It can't if some of it is missing, and this says so. If that's only hidden by there being too many
	/// materials, it can still have some removed (<paramref name="removesMaterial"/>).
	/// </summary>
	public static bool CanEdit( Terrain terrain, bool removesMaterial = false )
	{
		if ( TerrainMaps.IsComplete( terrain.Storage ) ) return true;

		bool isHidden = TerrainMaps.CanSave( terrain.Storage );
		if ( isHidden && removesMaterial ) return true;

		Log.Warning( $"Can't edit {terrain.GameObject.Name}: " + (isHidden
			? $"some of its ground is painted with materials past the first {TerrainMaps.MaxMaterials}. Remove some materials, save it and open it again."
			: "some of its ground is missing or can't be read. Restore its files, remove those regions or generate new ground.") );
		return false;
	}

	/// <summary>
	/// Change a terrain's stored maps, regions, height range, materials or whether they blend by height, and show it, as one
	/// undo step. <paramref name="flags"/> are the maps it changes: both when it changes the regions or the resolution.
	/// They have to be some if it changes the height range or the materials, which the ground depends on.
	/// <paramref name="clutter"/>, by the names of its kinds, replaces the clutter it has from a preset, unless it's null. Returns false
	/// without doing anything if some of the ground is missing, unless the change <paramref name="replaces"/> what it changes, or
	/// <paramref name="removesMaterial"/> and that's what it takes to show it.
	/// </summary>
	public static bool Change( Terrain terrain, string title, Terrain.SyncFlags flags, Action<TerrainStorage> change, Dictionary<string, ClutterDefinition> clutter = null, bool replaces = false, bool removesMaterial = false )
	{
		// This unpacks maps that an older engine stored, and only then does it show if they can't be read
		var before = new State( terrain.Storage, flags );
		if ( flags != 0 && !replaces && !CanEdit( terrain, removesMaterial ) ) return false;

		change( terrain.Storage );
		var after = new State( terrain.Storage, flags );

		Show( terrain, flags, after.Changed( before ) );
		Insert( terrain, title, before, after, clutter: clutter is null ? null : TerrainPresetClutter.Set( terrain, clutter ) );
		return true;
	}

	/// <summary>
	/// Change how far apart a terrain's texels are, and its height range, as one undo step. Its maps stay as they are, so it's stretched.
	/// </summary>
	public static void Resize( Terrain terrain, float unitsPerTexel, float height )
	{
		static void Set( Terrain target, (float Texel, float Height) size )
		{
			// Setting the height shows both
			target.Storage.TerrainSize = size.Texel * target.Storage.Resolution;
			target.TerrainHeight = size.Height;
		}

		if ( !CanEdit( terrain ) ) return;

		var (was, now) = ((terrain.Storage.TerrainSize / terrain.Storage.Resolution, terrain.Storage.TerrainHeight), (unitsPerTexel, height));
		Set( terrain, now );
		Insert( terrain, "Resize Terrain", x => Set( x, was ), x => Set( x, now ) );
	}

	/// <summary>
	/// Make an undo step of each edit to a terrain's material settings in the inspector.
	/// </summary>
	public static void Follow( Terrain terrain, SerializedObject settings )
	{
		static IEnumerable<SerializedProperty> Properties( SerializedObject of ) => of.Where( x => x.HasAttribute<PropertyAttribute>() );
		static object[] Values( SerializedObject of ) => Properties( of ).Select( x => x.GetValue<object>() ).ToArray();

		static void Set( Terrain target, object[] values )
		{
			foreach ( var (property, value) in Properties( target.Storage.MaterialSettings.GetSerialized() ).Zip( values ) )
				property.SetValue( value );
		}

		var before = Values( settings );
		settings.OnPropertyStartEdit += _ => before = Values( settings );
		settings.OnPropertyFinishEdit += _ =>
		{
			var (was, now) = (before, Values( settings ));
			if ( !terrain.IsValid() || was.SequenceEqual( now ) ) return;

			before = now;
			Insert( terrain, "Change Terrain Material Settings", x => Set( x, was ), x => Set( x, now ) );
		};
	}

	// The part of the maps that changed, or null when they're not in the same place any more
	static void Show( Terrain terrain, Terrain.SyncFlags flags, RectInt? changed )
	{
		if ( changed is not { } part )
		{
			terrain.Create();
			return;
		}

		terrain.UpdateMaterialsBuffer();
		if ( part.Width > 0 && part.Height > 0 ) terrain.ApplyStorageChanges( flags, part );
	}

	/// <summary>A terrain's materials and how they blend, and its ground if that's what's changing.</summary>
	sealed class State
	{
		readonly Terrain.SyncFlags _flags;
		readonly TerrainSnapshot _ground;
		readonly TerrainMaterial[] _materials;
		readonly float _height;
		readonly bool _heightBlend;

		public State( TerrainStorage storage, Terrain.SyncFlags flags )
		{
			_flags = flags;
			_materials = storage.Materials.ToArray();
			_height = storage.TerrainHeight;
			_heightBlend = storage.MaterialSettings.HeightBlendEnabled;
			if ( flags != 0 ) _ground = new TerrainSnapshot( storage );
		}

		/// <summary>The part of the maps that isn't as another has it, or null when they're not in the same place.</summary>
		public RectInt? Changed( State other ) => _height != other._height ? null : _ground is null ? default( RectInt ) : _ground.Changed( other._ground );

		/// <summary>
		/// Put this back in place of another, which came right after or before it. Another scene can have the same terrain, and what's been
		/// changed since stays. Returns false without doing anything if it can't.
		/// </summary>
		public bool Restore( Terrain terrain, State from, RectInt? edited )
		{
			var storage = terrain.Storage;
			var now = new State( storage, _flags );

			// The ground has its materials by their place in the list, so what's put back has to be of the ones that are there now
			bool materials = !_materials.SequenceEqual( from._materials ), height = _height != from._height;
			if ( !materials && _flags.HasFlag( Terrain.SyncFlags.Control ) && !now._materials.Take( _materials.Length ).SequenceEqual( _materials ) ) return false;

			// If this puts back the materials or the height range, any newer ground would be made of others or be at another height
			if ( materials && !now._materials.SequenceEqual( from._materials ) || height && now._height != from._height ) return false;
			if ( (materials || height) && !now._ground.IsSame( from._ground ) ) return false;
			if ( _ground?.Restore( storage, from._ground ) == false ) return false;

			if ( height ) storage.TerrainHeight = _height;
			if ( _heightBlend != from._heightBlend ) storage.MaterialSettings.HeightBlendEnabled = _heightBlend;
			if ( materials )
			{
				storage.Materials.Clear();
				storage.Materials.AddRange( _materials );
			}

			var changed = new State( storage, _flags ).Changed( now );
			Show( terrain, _flags, changed is { Width: > 0 } && edited is not null && _ground.Fits( storage ) ? edited : changed );
			return true;
		}
	}
}
