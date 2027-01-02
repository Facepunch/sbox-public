namespace Sandbox;

public partial class Terrain
{
	//
	// This stuff is mainly only useful for the editor, but people might want to do it at runtime.
	// Trying to make it as non-exposed as possible...
	//

	[Flags]
	public enum SyncFlags
	{
		Height = 1,
		Control = 2,
	}

	/// <summary>
	/// Called when the terrain has been modified (height, control, or holes), or created again with other ground
	/// </summary>
	public event Action<SyncFlags, RectInt> OnTerrainModified;


	bool _hasHoles;
	internal TerrainHoles _holes;

	RectInt WholeMap => new( 0, 0, Storage.Resolution, Storage.Resolution );

	RectInt ClampToResolution( RectInt region )
	{
		int max = Storage.Resolution;
		region.Left = Math.Clamp( region.Left, 0, max );
		region.Right = Math.Clamp( region.Right, region.Left, max );
		region.Top = Math.Clamp( region.Top, 0, max );
		region.Bottom = Math.Clamp( region.Bottom, region.Top, max );
		return region;
	}


	void UpdateHoleState( RectInt region )
	{
		_holes = TerrainHoles.Build( Storage.Source.Control, _holes, ClampToResolution( region ) );
		_hasHoles = _holes.Any;

		if ( _so.IsValid() )
			_so.Attributes.Set( "TerrainHasHoles", _hasHoles );
	}

	// What's changed through another terrain with the same storage, such as in another open scene, that this one doesn't draw or collide with yet.
	// All of it is null, when the maps have moved or have another size
	private (SyncFlags Flags, RectInt? Region)? _changedElsewhere;

	// Others would go on showing the ground as it was, and put it back when they're edited
	private void TellOthers( SyncFlags flags, RectInt? region )
	{
		foreach ( var scene in Scene.AllLive )
		{
			foreach ( var other in scene.GetAllComponents<Terrain>() )
			{
				if ( other == this || other.Storage != Storage || other._heightBounds is null ) continue;

				var before = other._changedElsewhere;
				other._changedElsewhere = (flags | (before?.Flags ?? 0), region is { } part && before is not { Region: null } ? Union( before?.Region, part ) : null);
			}
		}
	}

	/// <summary>
	/// Draw and collide with what's changed through another terrain with the same storage. That waits for an edit that's being made here to be read back.
	/// </summary>
	private void CatchUp()
	{
		if ( _changedElsewhere is not { } changed || _unread.Count > 0 || Storage is null ) return;

		_changedElsewhere = null;
		if ( changed.Region is not { } region )
		{
			Create( rebuildCollider: true );
			return;
		}

		region = ClampToResolution( region );
		UploadMaps( changed.Flags, region );
		if ( changed.Flags.HasFlag( SyncFlags.Height ) ) HeightsChanged( region );
		PatchCollision( changed.Flags, region );
		OnTerrainModified?.Invoke( changed.Flags, region );
	}

	// What's being edited on the GPU while the maps stream. Its textures go when it's all been read back
	internal TerrainEdit _edit;

	/// <summary>
	/// Where to edit the maps on the GPU: textures that have these texels, and one more around them for what reads its neighbours. The heights
	/// are there for either kind of edit, the control map only for its own. Call <see cref="HeightsChangedOnGpu"/> or
	/// <see cref="ControlChangedOnGpu"/> after each edit, and <see cref="SyncCPUTexture"/> once it's finished.
	/// </summary>
	internal (TerrainEdit.Part Heights, TerrainEdit.Part Control) BeginEdit( SyncFlags edits, RectInt region )
	{
		CatchUp();
		if ( _stream is null ) return (new( _heightMap, WholeMap ), new( _controlMap, WholeMap ));

		_edit ??= new();
		var maps = Storage.Source;
		region = ClampToResolution( new RectInt( region.Left - 1, region.Top - 1, region.Width + 2, region.Height + 2 ) );
		if ( _heightMap is not null ) _edit.Lend( _heightMap );
		else _edit.CoverHeights( maps.Heights, region );

		if ( edits.HasFlag( SyncFlags.Control ) )
		{
			if ( _controlMap is not null ) return (_edit.Heights, new( _controlMap, WholeMap ));
			_edit.CoverControl( maps.Control, region );
		}

		return (_edit.Heights, _edit.Control);
	}

	// Show an edit in the tiles, or if it wasn't in the textures BeginEdit gives then it was in the whole ones
	private void ChangedOnGpu( SyncFlags flags, RectInt region )
	{
		if ( _stream is null || region.Width <= 0 || region.Height <= 0 ) return;

		var part = flags == SyncFlags.Height ? _edit?.Heights : _edit?.Control;
		if ( part is { Texture: not null } edited && TerrainEdit.Contains( edited.Region, region ) ) _stream.Draw( _edit, flags, region );
		else UseWholeMaps();
	}

	// Put what's been edited and not read back in what's drawn, which has just been made from what the CPU has
	private void ShowEdits()
	{
		if ( _edit is null || _unread.Count == 0 ) return;

		_edit.CopyToWhole( _heightMap, _controlMap );
		if ( _heightMap is not null && _stream?.Heights is null && _edit.Heights.Texture is not null ) _edit.Lend( _heightMap );
		foreach ( var (region, flags) in _unread )
		{
			if ( flags.HasFlag( SyncFlags.Height ) ) RebakeNormalMap( region );
			_stream?.Draw( _edit, flags, region );
		}

		if ( _stream is null ) _edit.Clear();
	}

	/// <summary>
	/// Downloads dirty regions from the GPU texture maps onto the CPU, updating collider data and making changes saveable.
	/// This is used from the editor after modifying.
	/// </summary>
	public void SyncCPUTexture( SyncFlags flags, RectInt region )
	{
		if ( !Graphics.IsAvailable ) return;

		Assert.NotNull( Storage );

		region = ClampToResolution( region );

		RectInt? changed = null;
		if ( flags.HasFlag( SyncFlags.Height ) && ReadBack<ushort>( _heightMap, _edit?.Heights, region, ImageFormat.R16 ) is { } heights )
			changed = Storage.Write( heights.Region, heights.Texels );
		if ( flags.HasFlag( SyncFlags.Control ) && ReadBack<uint>( _controlMap, _edit?.Control, region, ImageFormat.R32_UINT ) is { } control
			&& Storage.Write( control.Region, control.Texels ) is { } painted )
			changed = Union( changed, painted );

		ForgetUnread( flags, region );

		// Gaps carry on from the ground beside them, whatever's been done to them
		if ( Storage.HasGaps )
		{
			region = Storage.LevelGaps( region );
			UploadWhole( flags, region );
		}

		// All of it, not only what changed: the normals drawn around an edit were close, not exact
		ReloadTiles( flags, region );
		if ( changed is not { } part )
			return;

		if ( flags.HasFlag( SyncFlags.Height ) )
			HeightsChanged( part );
		ApplyCollisionChanges( flags, part );

		// All of it for them too, as gaps have changed that the ground carries on into
		TellOthers( flags, region );
	}

	// The texels of a region that a map has on the GPU: all of them in the whole map, or those in the edit's texture, if there is one
	private static (RectInt Region, T[] Texels)? ReadBack<T>( Texture whole, TerrainEdit.Part? edited, RectInt region, ImageFormat format ) where T : unmanaged
	{
		var from = new TerrainEdit.Part( whole, region );
		int left = 0, top = 0;
		if ( whole is null )
		{
			if ( edited is not { Texture: not null } part ) return null;

			(left, top) = (part.Region.Left, part.Region.Top);
			from = part with { Region = TerrainEdit.Overlap( part.Region, region ) };
		}

		if ( from.Region.Width <= 0 || from.Region.Height <= 0 ) return null;

		var texels = GC.AllocateUninitializedArray<T>( from.Region.Width * from.Region.Height );
		from.Texture.GetPixels( (from.Region.Left - left, from.Region.Top - top, from.Region.Width, from.Region.Height), 0, 0, texels.AsSpan(), format );
		return (from.Region, texels);
	}

	// Give the tiles that are drawn what the CPU has in a region
	private void ReloadTiles( SyncFlags flags, RectInt region )
	{
		if ( _stream is null || region.Width <= 0 || region.Height <= 0 ) return;

		_stream.Reload( Storage.Source, flags, region );
		ShowEdits();
	}

	/// <summary>
	/// Updates the GPU texture maps with the CPU data
	/// </summary>
	public void SyncGPUTexture()
	{
		Storage.LevelGaps( WholeMap );
		UploadMaps( SyncFlags.Height | SyncFlags.Control, WholeMap );
		HeightsChanged( WholeMap );
		TellOthers( SyncFlags.Height | SyncFlags.Control, WholeMap );
	}

	/// <summary>Write the CPU's maps to the GPU in <paramref name="region"/> (texels, on the map).</summary>
	void UploadMaps( SyncFlags flags, RectInt region )
	{
		// Edits not read back are overwritten
		ForgetUnread( flags, region );
		if ( !Graphics.IsAvailable || region.Width <= 0 || region.Height <= 0 ) return;

		UploadWhole( flags, region );
		_edit?.Update( Storage.Source, flags, region );
		ReloadTiles( flags, region );
	}

	// What's whole on the GPU
	private void UploadWhole( SyncFlags flags, RectInt region )
	{
		if ( flags.HasFlag( SyncFlags.Height ) ) Upload( _heightMap, Storage.Source.Heights );
		if ( flags.HasFlag( SyncFlags.Control ) ) Upload( _controlMap, Storage.Source.Control );

		void Upload<T>( Texture whole, TerrainMap<T> map ) where T : unmanaged =>
			whole?.Update<T>( map.Read( region ), region.Left, region.Top, region.Width, region.Height );
	}

	/// <summary>
	/// Applies CPU-side storage changes to rendering and collision, then notifies terrain-dependent systems. Only the maps in
	/// <paramref name="flags"/> are updated, and only in <paramref name="region"/> (texels).
	/// </summary>
	public void ApplyStorageChanges( SyncFlags flags, RectInt region )
	{
		Assert.NotNull( Storage );

		region = Storage.LevelGaps( ClampToResolution( region ) );

		UploadMaps( flags, region );
		if ( flags.HasFlag( SyncFlags.Height ) )
			HeightsChanged( region );

		ApplyCollisionChanges( flags, region );
		TellOthers( flags, region );
	}

	void ApplyCollisionChanges( SyncFlags flags, RectInt region )
	{
		var revision = Storage.MapsRevision;
		Storage.MapsChanged();
		UpdateCollision( flags, region );

		// A regional patch keeps a current shape current, but cannot catch up on another terrain's edits.
		if ( _shapeSource.Revision == revision )
			_shapeSource.Revision = Storage.MapsRevision;

		OnTerrainModified?.Invoke( flags, region );
	}

	/// <summary>
	/// Update the collider heights/materials from the current CPU data for a region.
	/// </summary>
	public void UpdateCollision( SyncFlags flags, RectInt region )
	{
		Assert.NotNull( Storage );
		if ( (flags & (SyncFlags.Height | SyncFlags.Control)) != 0 )
			SetBakedPhysics( null );

		PatchCollision( flags, ClampToResolution( region ) );
	}

	private void PatchCollision( SyncFlags flags, RectInt region )
	{
		UpdateCollider( flags, region );

		if ( flags.HasFlag( SyncFlags.Height ) )
			RebakeNormalMap( region );
		if ( flags.HasFlag( SyncFlags.Control ) )
			UpdateHoleState( region );
	}
}
