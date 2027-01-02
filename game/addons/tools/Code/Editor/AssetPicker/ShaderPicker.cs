using Editor.AssetPickers;
using System.IO;

namespace Editor;

[AssetPicker( typeof( Shader ) )]
internal class ShaderPicker : SimplePicker
{
	// What's left out, asked once a picker rather than for every letter searched
	readonly Dictionary<Asset, bool> _filtered = new();

	// The first shader after the project's own, which has a line above it
	IAssetListEntry _firstShared;

	public ShaderPicker( Widget parent, AssetType assetType, PickerOptions options ) : base( parent, assetType, options )
	{
		_tabSelect.OnSelectedChanged = _ =>
		{
			SetRowSize();
			Refresh();
		};

		SetRowSize();
	}

	// Local shaders all have the same icon, so they're plain rows. Cloud ones have a picture each
	void SetRowSize()
	{
		var local = _tabSelect.SelectedIndex == 0;
		_assetList.ItemSize = new Vector2( 0, local ? 24 : 64 );
		_assetList.ItemSpacing = local ? 0 : 8;
	}

	protected override bool ShouldFilterAsset( Asset asset )
	{
		if ( _filtered.TryGetValue( asset, out var filtered ) ) return filtered;

		return _filtered[asset] = base.ShouldFilterAsset( asset ) || asset.IsFromMount || (Options.MaterialShadersOnly && !asset.IsMaterialShader);
	}

	/// <summary>
	/// The project's own shaders, then everything else.
	/// </summary>
	protected override IEnumerable<IAssetListEntry> Sort( IEnumerable<IAssetListEntry> items )
	{
		var assets = Project.Current?.GetAssetsPath()?.NormalizeFilename( false, false ).TrimEnd( '/' ) + "/";

		var groups = items
			.OrderBy( x => Path.GetFileNameWithoutExtension( x.Name ), StringComparer.OrdinalIgnoreCase )
			.ToLookup( x => x is AssetEntry { Asset: { } asset } && asset.AbsolutePath.StartsWith( assets, StringComparison.OrdinalIgnoreCase ) );

		_firstShared = groups.Contains( true ) ? groups[false].FirstOrDefault() : null;
		return groups[true].Concat( groups[false] );
	}

	public override void SetSelection( Asset asset )
	{
		// What's used now is listed whatever it is
		if ( asset is not null && ShouldFilterAsset( asset ) )
		{
			_filtered[asset] = false;
			Refresh();
		}

		base.SetSelection( asset );
	}

	protected override void PaintLocalAsset( Rect rect, IAssetListEntry entry )
	{
		if ( entry is not AssetEntry { Asset: { } asset } )
		{
			base.PaintLocalAsset( rect, entry );
			return;
		}

		if ( entry == _firstShared )
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.Text.WithAlpha( 0.15f ) );
			Paint.DrawRect( rect with { Height = 1 } );
		}

		var selected = Paint.HasSelected || Paint.HasPressed;
		if ( selected || Paint.HasMouseOver )
		{
			Paint.ClearPen();
			Paint.SetBrush( selected ? Theme.SelectedBackground : Theme.SurfaceBackground.WithAlpha( 0.5f ) );
			Paint.DrawRect( rect, 2 );
		}

		var row = rect.Shrink( 8, 0 );
		Paint.SetPen( Theme.Text );
		row.Left = Paint.DrawText( row, asset.Name, TextFlag.LeftCenter ).Right + 16;

		var folder = Path.GetDirectoryName( asset.RelativePath )?.Replace( '\\', '/' ) ?? "";
		Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) );
		Paint.DrawText( row, Paint.GetElidedText( folder, row.Width, ElideMode.Left ), TextFlag.RightCenter );
	}
}
