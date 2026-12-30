using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Show only fields that can be edited on the entire selection. Each visible row
/// binds one property regardless of how many nodes share the value.</summary>
[StyleSheet.Inline( "shadergraph-selection", """
	.shared-values .mixed:not(:focus) > .content-label,
	.shared-values .mixed > .colortextentry:not(:focus) > .content-label { content: "Mixed"; color: #bfc7c9; }
	.shared-values .hint { padding: 8px 0; color: #bfc7c9; white-space: normal; }
	""" )]
internal sealed class SelectionForm : UI.Form
{
	private readonly GraphPage page;
	private readonly List<Action> refresh = [];
	private (long History, long Defaults) displayed;
	private (long, long) Revision => (page.Document.History.Version, page.Document.FunctionDefaultsRevision);

	internal SelectionForm( GraphPage page )
	{
		this.page = page;
		AddClass( "shared-values" );
		AddHeader( $"{page.SelectionCount} nodes selected", "select_all" );

		var selection = page.Selection.ToArray();
		if ( !selection.Any( node => node.IsOutput ) && page.Document.Describe( selection[0] ) is {} type )
		{
			if ( type.ConstantWidth > 0 ) AddField( selection, null );
			foreach ( var input in type.Parameters ?? [] )
				if ( input.IsEditable ) AddField( selection, input.Name );
		}

		if ( refresh.Count == 0 )
			Add.Label( "No shared editable values. Select a single node to see all its properties.", "hint" );
		displayed = Revision;
	}

	private void AddField( GraphNode[] selection, string port )
	{
		var targets = new GraphNumericField[selection.Length];
		GraphNumericField first = null;
		for ( int i = 0; i < selection.Length; ++i )
		{
			var node = selection[i];
			var type = page.Document.Describe( node );
			if ( type == null || (node.Kind == "SubgraphNode" && node.OverrideError != null) ) return;
			var input = port == null ? null : type.EditableInput( port );
			if ( port == null ? type.ConstantWidth == 0 : input == null || node.Source( port ) != null ) return;

			var field = new GraphNumericField( page.Document, node, input?.Width ?? type.ConstantWidth, input );
			first ??= field;
			if ( field.Width != first.Width || field.IsBoolean != first.IsBoolean || field.IsIndex != first.IsIndex || field.IsInteger != first.IsInteger ||
				field.IsColor != first.IsColor || field.Label != first.Label ) return;
			targets[i] = field;
		}

		int mixed;
		try { mixed = MixedComponents( targets ); }
		catch ( GraphCompileException ) { return; } // Repair damaged inputs individually.

		var editors = new BaseControl[first.IsColor ? 1 : first.Width];
		var action = "Change " + first.Label;
		var property = first.CreateProperty( value => Write( value, -1 ) ).GetCustomizable();
		property.SetDescription( $"Edit {property.DisplayName} on all selected nodes. Mixed means the current values differ." );
		var control = ShaderGraphWindow.AddRow( this, property );

		// Bind each component by its property name. Native controls may enumerate
		// the entries in any order. A whole vector write still replaces all axes.
		if ( control is UI.VectorControl )
		{
			foreach ( var entry in control.Children.OfType<UI.NumberEntry>() )
			{
				if ( entry.Property is not {} component ) continue;
				int axis = "xyzw".IndexOf( component.Name, StringComparison.Ordinal );
				editors[axis] = entry;
				entry.Property = EditorTypeLibrary.CreateProperty( component.Name, () => component.As.Float, v => Write( [v], axis ) );
			}
		}
		else editors[0] = control;

		if ( !first.IsColor && first.DragStep > 0 && targets.All( field => field.DragStep == first.DragStep ) )
			NumberDrag.Bind( control, first );

		ShowMixed( mixed );
		refresh.Add( () => ShowMixed( MixedComponents( targets ) ) );

		void ShowMixed( int mask )
		{
			if ( editors[0] is UI.SwitchControl toggle ) toggle.Label = mask != 0 ? "Mixed" : null;
			for ( int i = 0; i < editors.Length; i++ )
				editors[i].SetClass( "mixed", editors.Length == 1 ? mask != 0 : (mask & (1 << i)) != 0 );
		}

		void Write( ReadOnlySpan<float> values, int axis )
		{
			var history = page.Document.History;
			var current = displayed == Revision;
			history.BeginValue( action, page.Level, null, port, targets.Length );
			Span<float> vector = stackalloc float[first.Width];
			try
			{
				foreach ( var field in targets )
				{
					if ( axis < 0 ) field.Set( values );
					else
					{
						field.ReadValues( vector );
						vector[axis] = values[0];
						field.Set( vector );
					}
				}
			}
			catch ( Exception error )
			{
				history.Cancel();
				page.Report( error );
				return;
			}

			// All targets now agree on the edited axes. Avoid scanning the selection again
			// on every pointer move. Undo and external edits still refresh every row.
			if ( current )
			{
				if ( axis < 0 ) ShowMixed( 0 );
				else editors[axis].RemoveClass( "mixed" );
				displayed = Revision;
			}
			page.FinishValue( this );
		}
	}

	private static int MixedComponents( GraphNumericField[] targets )
	{
		Span<float> first = stackalloc float[targets[0].Width];
		Span<float> current = stackalloc float[first.Length];
		targets[0].ReadValues( first );
		int mask = 0;
		foreach ( var field in targets.AsSpan( 1 ) )
		{
			field.ReadValues( current );
			for ( int i = 0; i < first.Length; i++ )
				if ( first[i] != current[i] ) mask |= 1 << i;
		}
		return mask;
	}

	public override void Tick()
	{
		base.Tick();
		if ( displayed == Revision ) return;
		displayed = Revision;
		foreach ( var update in refresh ) update();
	}
}
