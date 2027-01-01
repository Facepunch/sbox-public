using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;

namespace Editor.TerrainEditor;

/// <summary>
/// A terrain's materials. Click one to paint with it, drag it to reorder them, right-click to take it out. Takes materials
/// dropped from the asset browser, and the cloud's.
/// </summary>
sealed class TerrainMaterialGrid : Panel
{
	readonly Func<Terrain> _find;
	readonly Panel _cells;
	readonly List<TerrainMaterial> _shown = new();

	Terrain Terrain => _find() is { } terrain && terrain.IsValid() && terrain.Storage is not null ? terrain : null;

	public TerrainMaterialGrid( Func<Terrain> terrain )
	{
		_find = terrain;
		AddClass( "material-grid" );
		_cells = Add.Panel( "cells" );

		var buttons = Add.Panel( "buttons" );
		buttons.AddChild( new PanelButton( "Browse", "search", "flatbutton", () => { if ( Terrain is { } x ) TerrainMaterials.Browse( x ); } )
		{ Tooltip = "Add materials from the project or the cloud" } );
		buttons.AddChild( new PanelButton( "New", "add", "flatbutton", () => { if ( Terrain is { } x ) TerrainMaterials.CreateNew( x ); } )
		{ Tooltip = "Make a new material and add it" } );

		Rebuild( [] );
		Refresh();
	}

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	void Refresh()
	{
		var materials = Terrain?.Storage.Materials ?? [];
		if ( !_shown.SequenceEqual( materials ) ) Rebuild( materials );

		foreach ( var panel in _cells.Children )
		{
			if ( panel is Cell cell ) cell.SetClass( "selected", cell.Index == PaintTextureTool.SplatChannel );
		}
	}

	void Rebuild( List<TerrainMaterial> materials )
	{
		_shown.Clear();
		_shown.AddRange( materials );
		_cells.DeleteChildren( true );

		for ( int i = 0; i < materials.Count; i++ ) _cells.AddChild( new Cell( this, i, materials[i] ) );
		if ( materials.Count == 0 ) _cells.Add.Label( "No materials yet. Drop some here.", "hint" );
	}

	protected override void OnDrop( PanelEvent e )
	{
		if ( e is not DropEvent drop || Terrain is not { } terrain ) return;

		var type = AssetType.FromExtension( "tmat" );
		var assets = drop.Files.Select( AssetSystem.FindByPath ).Where( x => x?.AssetType == type ).ToArray();
		bool package = assets.Length == 0 && Uri.TryCreate( drop.Text, UriKind.Absolute, out var uri ) && uri.Scheme == "https";

		SetClass( "drop-target", (package || assets.Length > 0) && !drop.IsDrop );
		if ( !package && assets.Length == 0 ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();
		if ( !drop.IsDrop ) return;

		if ( package ) _ = AddPackage( terrain, drop.Text );
		else TerrainMaterials.Add( terrain, assets.Select( x => x.LoadResource<TerrainMaterial>() ) );
	}

	protected override void OnDragLeave( PanelEvent e ) => RemoveClass( "drop-target" );

	static async Task AddPackage( Terrain terrain, string url )
	{
		var asset = await AssetSystem.InstallAsync( url );
		if ( !terrain.IsValid() || terrain.Storage is null ) return;

		if ( asset?.LoadResource<TerrainMaterial>() is { } material ) TerrainMaterials.Add( terrain, [material] );
		else Log.Warning( $"{url} isn't a terrain material." );
	}

	sealed class Cell : Panel, AssetSystem.IEventListener
	{
		readonly TerrainMaterialGrid _grid;
		readonly Asset _asset;

		public int Index { get; }

		public override bool WantsDrag => true;

		public Cell( TerrainMaterialGrid grid, int index, TerrainMaterial material )
		{
			_grid = grid;
			_asset = material is null ? null : AssetSystem.FindByPath( material.ResourcePath );
			Index = index;
			AddClass( "cell" );

			var thumb = Add.Panel( "thumb" );
			if ( _asset is not null ) thumb.Style.BackgroundImage = Texture.Load( $"thumb:{_asset.RelativePath}" );
			else thumb.Add.Icon( "error", "missing" );

			Add.Label( material?.ResourceName ?? "Missing", "name" );
			Tooltip = _asset?.RelativePath ?? material?.ResourcePath ?? "This material's file is missing";
			EditorEvent.Register( this );
		}

		public override void OnDeleted()
		{
			EditorEvent.Unregister( this );
			base.OnDeleted();
		}

		// A change drops the thumbnail, and only the asset browser asks for the next by drawing it
		void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
		{
			if ( asset == _asset ) asset?.RebuildThumbnail();
		}

		protected override void OnClick( MousePanelEvent e )
		{
			PaintTextureTool.SplatChannel = Index;
			e.StopPropagation();
		}

		protected override void OnDoubleClick( MousePanelEvent e )
		{
			_asset?.OpenInEditor();
			e.StopPropagation();
		}

		protected override void OnRightClick( MousePanelEvent e )
		{
			e.StopPropagation();
			if ( _grid.Terrain is not { } terrain ) return;

			var menu = new Sandbox.UI.Menu();
			menu.AddOption( "Edit Material", "edit", () => _asset?.OpenInEditor() ).Enabled = _asset is not null;
			menu.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( _asset, true ) ).Enabled = _asset is not null;
			menu.AddSeparator();
			menu.AddOption( "Remove", "delete", () => { if ( terrain.IsValid() ) TerrainMaterials.Remove( terrain, Index ); } );
			menu.Closed += _ => menu.Delete( true );
			menu.Open( this, Popup.PositionMode.UnderMouse );
		}

		protected override void OnDragStart( DragEvent e )
		{
			AddClass( "dragging" );
			e.StopPropagation();
		}

		protected override void OnDrag( DragEvent e ) => e.StopPropagation();

		protected override void OnDragEnd( DragEvent e )
		{
			RemoveClass( "dragging" );
			e.StopPropagation();
		}

		protected override void OnDragCancel( DragEvent e ) => OnDragEnd( e );

		protected override void OnDragEnter( PanelEvent e )
		{
			if ( Dragged( e ) is not { } source ) return;
			SetClass( "drop-before", source.Index > Index );
			SetClass( "drop-after", source.Index < Index );
		}

		protected override void OnDragLeave( PanelEvent e )
		{
			RemoveClass( "drop-before" );
			RemoveClass( "drop-after" );
		}

		protected override void OnDrop( PanelEvent e )
		{
			OnDragLeave( e );
			if ( Dragged( e ) is not { } source || _grid.Terrain is not { } terrain ) return;

			e.StopPropagation();
			TerrainMaterials.Move( terrain, source.Index, Index );
		}

		/// <summary>The other material being dragged over this one. Assets from outside go to the grid.</summary>
		Cell Dragged( PanelEvent e ) => e is not DropEvent && e.Target is Cell source && source != this && source._grid == _grid ? source : null;
	}
}
