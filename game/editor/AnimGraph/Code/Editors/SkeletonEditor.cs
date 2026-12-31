using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class SkeletonEditor : Panel
{
	private SkeletonDocument _document;
	private SkeletonDocument.BoneMask _selected;
	private UI.Button _masks, _actions, _rename;
	private Panel _details;
	private bool _floats = EditorCookie.Get( "SkeletonInspector.FloatWeights", false );
	private string _boneFilter = "", _floatFilter = "", _channelFilter = "";
	private bool _authoredOnly;

	public bool ReadOnly { get; init; }
	public Action<string> Committed { get; init; }
	public Action<SkeletonDocument.BoneMask> MaskPreviewed { get; init; }
	public BoneMaskWeights Weights { get; private set; }

	public SkeletonEditor()
	{
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexShrink = 0;
		Style.RowGap = 6;
	}

	public void SetDocument( Asset asset, SkeletonDocument document, string selectedMask = null )
	{
		DeleteChildren( true );
		_document = document;
		Weights = new BoneMaskWeights( document?.SourceSkeleton );
		if ( document == null )
		{
			Add.Label( asset.HasSourceFile ? "Couldn't read this skeleton. See the console for details."
				: "This skeleton has no source file. Its compiled bones are available in the preview." );
			return;
		}

		if ( document.SourceSkeleton == null ) Add.Label( "Compile this skeleton to choose bones and edit mask weights." );
		var root = document.RootBone;
		AddChild( new AnimationSettings( document, ReadOnly, name =>
		{
			Committed?.Invoke( name );
			if ( root == document.RootBone ) return;
			root = document.RootBone;
			RefreshMasks();
		} ) );

		_selected = document.Masks.FirstOrDefault( mask => mask.Name == selectedMask );
		var bar = AddChild<UI.Toolbar>();
		bar.AddClass( "animation-section" );
		bar.Add.Label( "Bone Masks" );
		bar.AddSpacer();
		bar.AddButton( "", "add", AddMask ).Disabled = ReadOnly;
		_actions = bar.AddButton( "", "more_horiz", ShowMaskMenu );
		var row = Add.Panel();
		_masks = row.AddChild( new UI.Button( "", "arrow_drop_down", "animation-choice", SelectMask ) );
		_masks.Style.FlexGrow = 1;
		_rename = row.AddChild( new UI.Button( "", "edit", "animation-action", RenameMask ) );
		_rename.Tooltip = "Rename mask";
		_details = Add.Panel();
		_details.Style.FlexDirection = FlexDirection.Column;
		_details.Style.FlexShrink = 0;
		RefreshMasks();

		AddChild( new FloatChannels( document, ReadOnly, _channelFilter, filter => _channelFilter = filter, name =>
		{
			Committed?.Invoke( name );
			if ( _floats ) RefreshMasks();
		} ) );
	}

	private void RenameMask()
	{
		var mask = _selected;
		Prompt.Name( _rename, "Mask name", "Rename", mask.Name, name =>
		{
			if ( _document.Masks.Any( m => m != mask && string.Equals( m.Name, name, StringComparison.OrdinalIgnoreCase ) ) )
			{
				Log.Warning( "A mask with this name already exists." );
				return;
			}
			mask.Name = name;
			Committed?.Invoke( "Rename Mask" );
			_masks.Text = name;
		} );
	}

	private void SelectMask()
	{
		var menu = new UI.Menu();
		foreach ( var mask in _document.Masks )
			menu.AddOption( mask.Name ?? "Unnamed mask", () => { _selected = mask; RefreshMasks(); } ).Checked = mask == _selected;
		menu.Open( _masks, UI.Popup.PositionMode.BelowLeft );
	}

	private void RefreshMasks()
	{
		if ( !_document.Masks.Contains( _selected ) ) _selected = _document.Masks.FirstOrDefault();
		_details.DeleteChildren( true );
		_masks.Text = _selected?.Name ?? "No bone masks";
		_masks.Disabled = _selected == null;
		_rename.Disabled = _actions.Disabled = ReadOnly || _selected == null;
		Weights.Update( _selected );
		MaskPreviewed?.Invoke( _selected );
		if ( _selected == null )
		{
			_details.Add.Label( "Add a mask to blend a pose over part of the skeleton." );
			return;
		}

		var bar = _details.AddChild<UI.Toolbar>();
		bar.AddButton( "Bones", "account_tree", () => Switch( false ) ).Active = !_floats;
		bar.AddButton( "Float Channels", "tune", () => Switch( true ) ).Active = _floats;
		var weights = _details.AddChild( new MaskWeights( _document, _selected, Weights, _floats, ReadOnly,
			_floats ? _floatFilter : _boneFilter, _authoredOnly ) );
		weights.Committed = Committed;
		weights.Changed = () => MaskPreviewed?.Invoke( _selected );
		weights.FilterChanged = (text, authored) =>
		{
			if ( _floats ) _floatFilter = text;
			else _boneFilter = text;
			_authoredOnly = authored;
		};

		void Switch( bool value )
		{
			if ( value == _floats ) return;
			_floats = value;
			EditorCookie.Set( "SkeletonInspector.FloatWeights", value );
			RefreshMasks();
		}
	}

	private void AddMask()
	{
		if ( ReadOnly )
			return;

		_selected = new SkeletonDocument.BoneMask { Name = UniqueName( "mask" ) };
		_document.Masks.Add( _selected );
		Committed?.Invoke( "Add Mask" );
		RefreshMasks();
	}

	private void ShowMaskMenu()
	{
		if ( _selected is null || ReadOnly )
			return;

		var menu = new UI.Menu();
		menu.AddOption( "Duplicate Mask", "content_copy", () =>
		{
			var copy = new SkeletonDocument.BoneMask
			{
				Name = UniqueName( _selected.Name ),
				DefaultFloatChannelWeight = _selected.DefaultFloatChannelWeight,
				FloatChannelWeights = _selected.FloatChannelWeights.Select( weight => new SkeletonDocument.FloatChannelWeight { Channel = weight.Channel, Weight = weight.Weight } ).ToList(),
				Weights = _selected.Weights.Select( weight => new SkeletonDocument.BoneWeight { Bone = weight.Bone, Weight = weight.Weight } ).ToList()
			};
			_document.Masks.Insert( _document.Masks.IndexOf( _selected ) + 1, copy );
			_selected = copy;
			Committed?.Invoke( "Duplicate Mask" );
			RefreshMasks();
		} );
		menu.AddOption( "Delete Mask", "delete", () =>
		{
			_document.Masks.Remove( _selected );
			_selected = null;
			Committed?.Invoke( "Delete Mask" );
			RefreshMasks();
		} );
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private string UniqueName( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			name = "mask";

		var index = 1;
		while ( _document.Masks.Any( mask => string.Equals( mask.Name, $"{name}_{index}", StringComparison.OrdinalIgnoreCase ) ) )
			index++;

		return $"{name}_{index}";
	}
}
