using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Bind a bounded track and an unrestricted number to the same component.</summary>
[StyleSheet.Inline( "shadergraph-sliders", """
	.parameter-sliders { flex-direction: column; flex-grow: 1; gap: 4px; }
	.parameter-sliders > .axis { align-items: center; gap: 4px; }
	.parameter-sliders > .axis > NumberEntry { width: 80px; flex-shrink: 0; font-size: 11px; }
	.parameter-sliders > .axis > NumberEntry > .prefix-label { width: 18px; margin-right: 4px; }
	.parameter-sliders .slidercontrol.property > .prefix-chip { display: none; }
	.parameter-sliders .slidercontrol.property { min-height: 24px; }
	""" )]
internal sealed class ParameterSliders : Panel
{
	private readonly GraphNode node;
	private readonly int width, first;
	private readonly UI.SliderControl[] tracks;
	private GraphNode.NumericStyle style;

	internal ParameterSliders( GraphNumericField field, SerializedProperty property, int component = -1 )
	{
		AddClass( "parameter-sliders" );
		node = field.Node;
		width = field.Width;
		first = component < 0 ? 0 : component;
		tracks = new UI.SliderControl[component < 0 ? width : 1];
		SerializedObject components = null;
		if ( width > 1 ) property.TryGetAsObject( out components );
		for ( int i = 0; i < tracks.Length; i++ )
		{
			var part = components == null ? property : components.GetProperty( "xyzw"[first + i].ToString() );
			var row = Add.Panel( "axis" );
			var entry = row.AddChild<UI.NumberEntry>();
			if ( tracks.Length > 1 ) entry.Prefix = "XYZW"[i].ToString();
			entry.Property = part;
			var slider = tracks[i] = row.AddChild<UI.SliderControl>();
			slider.Property = part;
			slider.ShowTextEntry = slider.ShowValueTooltip = false;
		}
		Refresh();
	}

	public override void Tick()
	{
		base.Tick();
		if ( style != node.Style ) Refresh();
	}

	private void Refresh()
	{
		style = node.Style;
		for ( int i = 0; i < tracks.Length; i++ )
		{
			var range = node.SliderRange( width, first + i ) ?? new Vector2( 0, 1 );
			var slider = tracks[i];
			slider.Min = range.x;
			slider.Max = range.y;
			slider.Step = node.ParameterStep;
			slider.Tooltip = $"Drag between {range.x} and {range.y}. Type a number to go beyond the limits.";
		}
	}

	internal static void AddRanges( UI.Form form, GraphPage page, GraphNumericField field )
	{
		var node = field.Node;
		for ( int i = 0; i < field.Width; i++ )
		{
			if ( node.SliderRange( field.Width, i ) != null ) continue;
			form.AddChild<UI.Toolbar>().AddButton( "Reset invalid ranges", "restart_alt", () =>
				page.Run( () => page.Edit( "Reset Ranges", () => page.Document.SetParameterControl( node, NumericControl.Slider, 0, 1 ), node.Id, "Control" ) ) )
				.Tooltip = "Restore every slider to a range of zero to one.";
			return;
		}

		for ( int i = 0; i < field.Width; i++ )
		{
			var index = i;
			var axis = "XYZW"[i].ToString();
			var name = field.Width == 1 ? "Range" : $"Range {axis}";
			Vector2 Read() => node.SliderRange( field.Width, index ) ?? new Vector2( 0, 1 );
			void Write( Vector2 value )
			{
				// Ignore crossed handles and incomplete numbers while typing. Keep the last valid range.
				if ( value.x >= value.y || !float.IsFinite( value.y - value.x ) ) return;
				page.EditValue( form, node, "Range", () => page.Document.SetParameterControl( node, NumericControl.Slider, value.x, value.y, axis ) );
			}
			var hint = new DescriptionAttribute( "Minimum and maximum for the slider. The minimum must be less than the maximum." );
			var limits = field.IsInteger
				? EditorTypeLibrary.CreateProperty( name, () => (Vector2Int)Read(), value => Write( value ), [hint] )
				: EditorTypeLibrary.CreateProperty( name, Read, Write, [hint] );
			var row = ShaderGraphWindow.AddRow( form, limits );
			foreach ( var entry in row.Children.OfType<UI.NumberEntry>() )
			{
				if ( entry.Property == null ) continue;
				entry.Prefix = entry.HasClass( "x" ) ? "Min" : "Max";
				entry.PrefixLabel.Style.Width = 30;
			}
		}
	}
}
