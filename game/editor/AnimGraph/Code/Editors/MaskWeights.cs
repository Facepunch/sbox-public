using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>One virtualized list for inherited bone weights and channel overrides.</summary>
internal sealed class MaskWeights : Panel
{
	private sealed record Entry( string Name, int Depth = 0, bool Included = true, bool Declared = true );
	private readonly List<Entry> _entries = [];
	private readonly SkeletonDocument.BoneMask _mask;
	private readonly BoneMaskWeights _weights;
	private readonly UI.TreeView<Entry> _tree;
	private readonly UI.TextEntry _search;
	private readonly UI.Label _empty;
	private readonly bool _floats, _readOnly;
	private bool _authoredOnly;
	private bool _changed;
	private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

	public Action<string> Committed { get; set; }
	public Action Changed { get; set; }
	public Action<string, bool> FilterChanged { get; set; }

	public MaskWeights( SkeletonDocument document, SkeletonDocument.BoneMask mask, BoneMaskWeights weights,
		bool floats, bool readOnly, string search, bool authoredOnly )
	{
		_mask = mask;
		_weights = weights;
		_floats = floats;
		_readOnly = readOnly;
		_authoredOnly = authoredOnly;
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexShrink = 0;
		if ( floats )
		{
			var declared = document.FloatChannelSets.SelectMany( set => set.Channels ).ToHashSet( Names );
			foreach ( var channel in declared.Union( mask.FloatChannelWeights.Select( w => w.Channel ), Names ).Order( Names ) )
				_entries.Add( new Entry( channel, Declared: declared.Contains( channel ) ) );

			var row = Add.Panel();
			row.Style.AlignItems = Align.Center;
			row.Add.Label( "Default Weight" ).Style.FlexGrow = 1;
			var slider = AddSlider( row );
			slider.Value = mask.DefaultFloatChannelWeight;
			slider.OnValueChanged = value =>
			{
				if ( readOnly ) return;
				mask.DefaultFloatChannelWeight = value;
				_changed = true;
				_tree.Refresh();
			};
		}
		else
		{
			// Skeleton bones are in parent-first order.
			bool trimmed = weights.Bones.Any( bone => Names.Equals( bone.Name, document.RootBone ) );
			foreach ( var (name, parent) in weights.Bones )
			{
				var ancestor = parent >= 0 ? _entries[parent] : null;
				_entries.Add( new Entry( name, (ancestor?.Depth ?? -1) + 1,
					!trimmed || Names.Equals( name, document.RootBone ) || ancestor?.Included == true ) );
			}
		}

		var bar = AddChild<UI.Toolbar>();
		_search = bar.AddChild( new UI.TextEntry { Text = search, Placeholder = floats ? "Search channels..." : "Search bones...", Icon = "search" } );
		_search.Style.FlexGrow = 1;
		_search.OnTextEdited = _ => Filter();
		bar.AddToggle( "", "edit_note", authoredOnly, value => { _authoredOnly = value; Filter(); } ).Tooltip = "Only show authored weights";

		_tree = AddChild( new UI.TreeView<Entry> { OnRow = BindRow, RowHeight = 30 } );
		_empty = Add.Label( "" );
		Filter();
	}

	private float? Authored( string name ) => _floats
		? _mask.FloatChannelWeights.FirstOrDefault( w => Names.Equals( w.Channel, name ) )?.Weight
		: _mask.Weights.FirstOrDefault( w => Names.Equals( w.Bone, name ) )?.Weight;

	private void Filter()
	{
		var text = _search.Text ?? "";
		var rows = _entries.Where( e => e.Name.Contains( text, StringComparison.OrdinalIgnoreCase ) && (!_authoredOnly || Authored( e.Name ) != null) ).ToArray();
		_tree.Roots = rows;
		_tree.Style.Height = Math.Min( rows.Length, 8 ) * _tree.RowHeight;
		_tree.Style.Display = rows.Length > 0 ? DisplayMode.Flex : DisplayMode.None;
		_empty.Text = _entries.Count == 0 ? (_floats ? "No float channels." : "No compiled bones available.") : "No matching weights.";
		_empty.Style.Display = rows.Length == 0 ? DisplayMode.Flex : DisplayMode.None;
		FilterChanged?.Invoke( text, _authoredOnly );
	}

	private UI.SliderControl AddSlider( Panel row )
	{
		var slider = row.AddChild( new UI.SliderControl( 0, 1, 0.01f ) { ShowTextEntry = true } );
		slider.Style.Width = Length.Percent( 48 );
		slider.AddEventListener( "onmouseup", Commit );
		slider.AddEventListener( "onblur", Commit );
		return slider;
	}

	private void BindRow( TreeRow row, Entry item )
	{
		if ( row.UserData is not ValueTuple<UI.SliderControl, UI.Button> controls )
		{
			row.IconName = null;
			row.Expander.Style.Display = DisplayMode.None;
			controls = (AddSlider( row.Content ), row.Content.AddChild( new UI.Button( "", "restart_alt", "animation-action", () => Clear( _tree.GetRowItem( row.RowIndex ) ) ) ));
			controls.Item1.OnValueChanged = value => SetWeight( _tree.GetRowItem( row.RowIndex ), value );
			row.UserData = controls;
		}
		var (slider, clear) = controls;
		var authored = Authored( item.Name );
		row.Text = item.Name;
		row.Label.Style.MarginLeft = Math.Min( item.Depth * 6, 48 );
		row.Label.Style.FontColor = !item.Declared ? GraphColors.Yellow : authored.HasValue ? GraphColors.Green : GraphColors.Muted;
		row.Tooltip = !item.Declared ? "This channel is missing from the skeleton." : item.Name;
		slider.Value = authored ?? (_floats ? _mask.DefaultFloatChannelWeight : _weights.Values.GetValueOrDefault( item.Name ));
		slider.Tooltip = authored.HasValue ? "Authored weight" : "Inherited weight. Edit to override.";
		slider.Style.Opacity = item.Included ? 1 : 0.3f;
		slider.Style.PointerEvents = item.Included && !_readOnly ? PointerEvents.All : PointerEvents.None;
		clear.Disabled = !authored.HasValue || _readOnly;
		clear.Tooltip = "Clear override";
	}

	private void SetWeight( Entry item, float value )
	{
		if ( _readOnly || !item.Included ) return;
		if ( _floats )
		{
			var existing = _mask.FloatChannelWeights.FirstOrDefault( w => Names.Equals( w.Channel, item.Name ) );
			if ( existing == null ) _mask.FloatChannelWeights.Add( new() { Channel = item.Name, Weight = value } );
			else existing.Weight = value;
		}
		else
		{
			var existing = _mask.Weights.FirstOrDefault( w => Names.Equals( w.Bone, item.Name ) );
			if ( existing == null ) _mask.Weights.Add( new() { Bone = item.Name, Weight = value } );
			else existing.Weight = value;
			_weights.Update( _mask );
			Changed?.Invoke();
		}
		_changed = true;
		_tree.Refresh();
	}

	private void Commit()
	{
		if ( !_changed ) return;
		_changed = false;
		Committed?.Invoke( _floats ? "Set Float Channel Weight" : "Set Bone Weight" );
	}

	private void Clear( Entry item )
	{
		if ( _readOnly ) return;
		if ( _floats ) _mask.FloatChannelWeights.RemoveAll( w => Names.Equals( w.Channel, item.Name ) );
		else
		{
			_mask.Weights.RemoveAll( w => Names.Equals( w.Bone, item.Name ) );
			_weights.Update( _mask );
		}
		Committed?.Invoke( _floats ? "Clear Float Channel Weight" : "Clear Bone Weight" );
		Filter();
	}
}
