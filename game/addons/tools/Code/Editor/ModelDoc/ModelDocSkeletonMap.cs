using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;

namespace Editor.ModelDoc;

internal sealed class ModelDocSkeletonMap : Panel
{
	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocPreview _preview;
	private readonly TreeView<object> _tree;
	private readonly Dictionary<string, List<object>> _chains = new( StringComparer.Ordinal );
	private readonly List<object> _roots = [];
	private Model _mappedModel;

	public Action<string> Status { get; set; }

	public ModelDocSkeletonMap( ModelDocPresenter presenter, ModelDocPreview preview )
	{
		_presenter = presenter;
		_preview = preview;
		AddClass( "modeldoc-tool-page" );

		Add.Label( "Humanoid mapping resolved against the compiled skeleton.", "modeldoc-tool-text" );

		// Chains are their id strings, elements are the mapping records
		_tree = AddChild( new TreeView<object>
		{
			Roots = _roots,
			GetChildren = x => x is string chain ? _chains[chain] : null,
			CanExpand = x => x is string,
			OnRow = BindRow
		} );
		_tree.AddClass( "grow" );

		var buttons = Add.Panel( "modeldoc-tool-bar" );
		buttons.AddChild( new PanelButton( "Load Mapping", "refresh", "flatbutton", LoadMapping ) );
		buttons.AddChild( new PanelButton( "Create Ragdoll From Mapping", "sports_volleyball", "flatbutton", CreateRagdoll ) ).AddClass( "primarybutton" );
	}

	public void Refresh()
	{
		if ( _mappedModel == _preview.PreviewModel )
			return;

		_mappedModel = null;
		SetElements( [] );
	}

	private void SetElements( IEnumerable<EditorUtility.SkeletonMapElement> elements )
	{
		_chains.Clear();
		foreach ( var chain in elements.GroupBy( x => x.ChainId, StringComparer.Ordinal ) )
			_chains[chain.Key] = [.. chain.Cast<object>()];

		_roots.Clear();
		_roots.AddRange( _chains.Keys );
		foreach ( var chain in _chains.Keys )
			_tree.Open( chain );
		_tree.Refresh();
	}

	private void LoadMapping()
	{
		_mappedModel = _preview.PreviewModel;

		var elements = EditorUtility.GetSkeletonMapping( _mappedModel );
		SetElements( elements );
		if ( elements.Count == 0 )
			Status?.Invoke( "No humanoid mapping could be resolved for this skeleton." );
	}

	private void CreateRagdoll()
	{
		var elements = EditorUtility.GetSkeletonMapping( _preview.PreviewModel );
		if ( elements.Count == 0 )
		{
			Status?.Invoke( "No humanoid mapping could be resolved for this skeleton." );
			return;
		}

		ModelDocWizards.CreateRagdollFromMapping( _presenter, _preview.PreviewModel, elements, Status ?? (_ => { }) );
	}

	private void BindRow( TreeRow row, object item )
	{
		if ( item is string chain )
		{
			row.Text = $"{chain} ({_chains[chain].Count})";
			row.SetClass( "unmapped", false );
			return;
		}

		var element = (EditorUtility.SkeletonMapElement)item;
		var mapped = !string.IsNullOrWhiteSpace( element.BoneName );
		row.Text = mapped ? $"{element.ElementId}  {element.BoneName}" : $"{element.ElementId}  (unmapped)";
		row.SetClass( "unmapped", !mapped );
	}
}
