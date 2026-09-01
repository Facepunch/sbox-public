using Sandbox.ModelDoc.Compile;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal sealed class ModelDocMorphExplorer : Panel
{
	private readonly ModelDocPreview _preview;
	private readonly TextEntry _filter;
	private readonly Panel _canvas;
	private Model _morphModel;
	private string _lastFilter = "";

	public ModelDocMorphExplorer( ModelDocPresenter presenter, ModelDocPreview preview )
	{
		_preview = preview;
		AddClass( "modeldoc-morphs" );

		var bar = Add.Panel( "modeldoc-tool-bar" );
		_filter = bar.AddChild( new TextEntry { Placeholder = "Filter Morphs", Icon = "search" } );
		_filter.AddClass( "grow" );
		_filter.OnTextEdited = _ => Rebuild();
		bar.AddChild( new PanelButton( "Reset", "restart_alt", "flatbutton", ResetMorphs ) );

		_canvas = Add.Panel( "modeldoc-tool-scroll morph-grid" );
	}

	public void Refresh()
	{
		if ( _morphModel == _preview.PreviewModel && _lastFilter == _filter.Text )
			return;

		Rebuild();
	}

	private void ResetMorphs()
	{
		var sceneModel = _preview.PreviewSceneModel;
		if ( sceneModel is null )
			return;

		foreach ( var name in _preview.PreviewModel?.Morphs?.Names ?? [] )
			sceneModel.Morphs.Set( name, 0 );

		Rebuild();
	}

	private void Rebuild()
	{
		_morphModel = _preview.PreviewModel;
		_lastFilter = _filter.Text ?? "";
		_canvas.DeleteChildren( true );

		var sceneModel = _preview.PreviewSceneModel;
		var names = (_morphModel?.Morphs?.Names ?? [])
			.Where( x => string.IsNullOrWhiteSpace( _lastFilter ) || x.Contains( _lastFilter, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( x => x, StringComparer.OrdinalIgnoreCase )
			.ToArray();

		if ( names.Length == 0 || sceneModel is null )
		{
			_canvas.Add.Label( _morphModel?.Morphs?.Names?.Length > 0 ? "No morphs match the filter." : "This model has no morphs.", "modeldoc-tool-empty" );
			return;
		}

		// Rows wrap into columns of inspector width, so a wide dock gets more columns rather than longer sliders
		foreach ( var name in names )
		{
			var row = _canvas.Add.Panel( "morph-row" );
			row.AddChild( new PanelLabel( name, "morph-name" ) { Tooltip = name } );
			var slider = row.AddChild( new SliderControl( 0, 1, 0.01f ) { ShowTextEntry = true, Value = sceneModel.Morphs.Get( name ) } );
			slider.AddClass( "grow" );
			slider.OnValueChanged = value => _preview.PreviewSceneModel?.Morphs.Set( name, value );
		}
	}
}
