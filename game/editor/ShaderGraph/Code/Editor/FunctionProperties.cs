using Sandbox;
using Sandbox.UI;
using System;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	private static void FunctionInput( UI.Form form, GraphPage page, GraphNode node )
	{
		var document = page.Document;
		PortFields( form, () => node.Declaration.DisplayName, () => node.Declaration.Type,
			label => page.Run( () => page.Edit( "Rename Input", () => document.RenameFunctionInput( node, label ), node.Id, "InputLabel" ) ),
			(width, kind) => page.Run( () => page.Edit( "Change Input Type", () => document.SetFunctionInputWidth( node, width, kind ), node.Id, "InputType" ) ) );
		if ( FunctionGraph.Kind( node.Declaration.Type ) == NumberKind.Float )
			AddRow( form, EditorTypeLibrary.CreateProperty( "Step", () => node.ParameterStep,
				value => page.Run( () => page.Edit( "Change Input Step", () => document.SetParameterStep( node, value ), node.Id, "Step" ) ),
				[new MinMaxAttribute( 0, float.MaxValue ), new DescriptionAttribute( "Increment when dragging the default or a caller's value. Zero allows continuous adjustment." )] ) );
		AddRow( form, EditorTypeLibrary.CreateProperty( "Section", () => node.Declaration.Section ?? "",
			value => page.Run( () => page.Edit( "Change Input Section", () => document.SetFunctionInputSection( node, value ), node.Id, "InputSection" ) ),
			[new DescriptionAttribute( "Inputs with the same section fold together on the function node. Leave empty to keep this input visible." )] ) );
	}

	// Capture only the stable key. Renames, undo and redo replace the immutable return declarations.
	private static void FunctionOutputs( UI.Form form, GraphPage page )
	{
		var document = page.Document;
		form.AddHeader( "Shader function", "functions" );
		AddRow( form, EditorTypeLibrary.CreateProperty( "Name", () => document.FunctionName ?? "",
			value => page.Run( () => page.Edit( "Rename Function", () => document.FunctionName = value, layoutOnly: true ) ),
			[new DescriptionAttribute( "Display name in Add Node and on function nodes. Leave empty to use the filename." )] ) );
		AddDescription( form, () => document.FunctionDescription ?? "",
			value => page.Run( () => page.Edit( "Edit Function Description", () => document.FunctionDescription = value, layoutOnly: true ) ),
			"Shown when hovering over a function node or its entry in Add Node." );
		AddRow( form, EditorTypeLibrary.CreateProperty( "Menu Category", () => document.MenuCategory ?? "",
			value => page.Run( () => page.Edit( "Change Function Category", () => document.MenuCategory = value, layoutOnly: true ) ),
			[new DescriptionAttribute( "Folder in Add Node. Leave empty to use the asset folder, or Functions for assets at the project root." )] ) );

		if ( document.MaterialOutput is not { Kind: "FunctionResult" } result ) return;

		if ( result.OutputListRepair is {} repair )
		{
			form.AddChild<UI.Toolbar>().AddButton( repair, "build", () => page.Run( () =>
				page.Edit( repair, document.RepairFunctionOutputs, result.Id, "FunctionOutputs" ) ) );
		}
		if ( result.Returns.NamedCount == 0 )
		{
			form.AddHeader( "Drag a wire to empty space and choose Function Output.", "info" );
			return;
		}

		foreach ( var key in result.FunctionSockets.Inputs )
		{
			FunctionOutput Port() => result.Returns.First( key ).GetValueOrDefault();
			void Edit( string title, string field, Action apply ) =>
				page.Run( () => page.Edit( title, apply, result.Id, field ) );

			form.AddHeader( Port().DisplayName, "output" );
			if ( result.Returns.HasMultiple )
			{
				var remove = form.Children.Last().AddChild( new UI.Button( "", "delete", "flatbutton",
					() => Edit( "Remove Output", "FunctionOutputs", () => document.RemoveFunctionOutput( key ) ) ) );
				remove.Style.MarginLeft = Length.Auto;
				remove.Tooltip = $"Remove {Port().DisplayName} and its wire from this function.";
			}

			PortFields( form, () => Port().DisplayName, () => Port().Type,
				label => Edit( "Rename Output", "OutputLabel", () => document.RenameFunctionOutput( key, label ) ),
				(width, kind) => Edit( "Change Output Type", "OutputType", () => document.SetFunctionOutputWidth( key, width, kind ) ) );

			var channel = new UI.DropDown();
			channel.Options.Add( new( "Unassigned", null, "" ) );
			foreach ( var name in document.PreviewMaterial.Inputs )
				channel.Options.Add( new( document.PreviewMaterial.PortLabel( name, false ), null, name ) );
			channel.Value = Port().Channel ?? "";
			channel.ValueChanged = value => Edit( "Map Preview Channel", "PreviewChannel",
				() => document.SetFunctionPreviewChannel( key, string.IsNullOrEmpty( value ) ? null : value ) );
			AddField( form, "Preview", channel, panel => GraphTooltip.Show( panel, "Preview",
				"Preview this output on a material channel. Each channel can use one output.", "Channel", "Unassigned" ) );
		}
	}

	private enum Components { Float = 1, Float2, Float3, Float4, Bool, Int, Int2, Int3 }

	private static void PortFields( UI.Form form, Func<string> name, Func<string> type, Action<string> rename, Action<int, NumberKind> resize )
	{
		AddRow( form, EditorTypeLibrary.CreateProperty( "Name", name, rename,
			[new DescriptionAttribute( "Rename this socket without breaking existing connections." )] ) );
		Components Read() => FunctionGraph.Kind( type() ) switch
		{
			NumberKind.Bool => Components.Bool,
			NumberKind.Int => Components.Int + (FunctionGraph.PortWidth( type() ) - 1),
			_ => (Components)FunctionGraph.PortWidth( type() )
		};
		void Write( Components value )
		{
			if ( value == Components.Bool ) resize( 1, NumberKind.Bool );
			else if ( value >= Components.Int ) resize( value - Components.Int + 1, NumberKind.Int );
			else resize( (int)value, NumberKind.Float );
		}
		AddRow( form, EditorTypeLibrary.CreateProperty( "Type", Read, Write,
			[new DescriptionAttribute( "Type passed between this function and its callers." )] ), compact: true );
	}
}
