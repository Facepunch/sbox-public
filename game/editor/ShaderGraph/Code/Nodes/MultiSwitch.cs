using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Editor.ShaderGraph;

// Wires and saved defaults use slot IDs. Renaming a label never rewrites a connection.
internal sealed class SwitchChoice( string[] slots, string[] names ) : ShaderChoice( "Default", slots, 0 )
{
	internal const int MaxInputs = 16;
	internal static readonly string[] Slots = Enumerable.Range( 1, MaxInputs ).Select( i => $"Input{i}" ).ToArray();
	internal override string[] SerializedOptions => Slots;
	internal NodeDefinition Reference { get; set; }
	internal string Error { get; init; }
	internal override DisplayInfo[] Labels { get; } = Array.ConvertAll( names, name => new DisplayInfo { Name = name } );
	internal override int Index( string value ) => Array.IndexOf( Options, value );
}

internal sealed partial class GraphNode
{
	private NodeDefinition multiSwitch;
	internal NodeDefinition MultiSwitch => multiSwitch ??= DescribeSwitch( ReadText( "InputNames" ) );
	internal NodeDefinition SwitchReference => ((SwitchChoice)MultiSwitch.Choices[0]).Reference ??= SurfaceCompiler.ReferenceType( MultiSwitch );

	internal static NodeDefinition DescribeSwitch( string text )
	{
		var names = text?.Split( '|', SwitchChoice.MaxInputs + 1, StringSplitOptions.TrimEntries ) ?? ["A", "B", "C"];
		var error = ValidateNames( names );
		if ( error != null ) names = ["A", "B", "C"];
		var ports = SwitchChoice.Slots[..names.Length];
		var choice = new SwitchChoice( ports, names ) { Error = error, Description = "Input used when the material follows the graph default." };
		return new( "MultiSwitch", ports, ["Result"], (c, n, _) => c.ChooseInput( n, n ), Category: "Logic",
			Aliases: ["Multi Switch", "Switch", "Selector"] )
		{
			Domain = NodeDomain.Surface, Choices = [choice],
			PortLabels = ports.Zip( names ).ToDictionary( pair => (pair.First, false), pair => pair.Second ),
			Description = "Choose one of up to 16 named inputs. Set a parameter name to expose a dropdown in the Material Editor."
		};
	}

	private static string ValidateNames( string[] names )
	{
		if ( names.Length is < 2 or > SwitchChoice.MaxInputs ) return "Use 2 to 16 inputs.";
		if ( names.Any( string.IsNullOrWhiteSpace ) || names.Append( "Graph Default" ).Distinct( StringComparer.OrdinalIgnoreCase ).Count() != names.Length + 1 )
			return "Give each input a unique name.";
		if ( names.Any( name => name.Any( c => char.IsControl( c ) || c is '|' or '"' or '\\' ) ) )
			return "Input names cannot contain pipes, quotes, backslashes or control characters.";
		return null;
	}

	// Row order belongs to the card. Material values, defaults and wires keep their slot IDs.
	internal const string SwitchOrderField = "SwitchInputOrder";
	internal bool IsMultiSwitch => Kind is "MultiSwitch" or "MultiSwitchReference";

	internal string[] SwitchRows( string[] slots )
	{
		if ( ReadText( SwitchOrderField ) is not {} order ) return slots;
		return order.Split( '|' ).Intersect( slots ).Union( slots ).ToArray();
	}

	internal void MoveSwitchRow( GraphDocument document, string from, string to )
	{
		var slots = document.Describe( this ).Inputs;
		var rows = SwitchRows( slots ).ToList();
		var target = rows.IndexOf( to );
		if ( target < 0 || !rows.Remove( from ) ) return;
		rows.Insert( target, from );
		SetSwitchRows( document, slots, rows );
	}

	private void SetSwitchRows( GraphDocument document, string[] slots, IEnumerable<string> rows )
	{
		SetText( document, SwitchOrderField, rows.SequenceEqual( slots ) ? null : string.Join( "|", rows ) );
	}

	internal void SetSwitchInputs( GraphDocument document, string[] names )
	{
		if ( ValidateNames( names ) is { } error ) throw new ArgumentException( error );
		if ( names.Length < MultiSwitch.Inputs.Length )
		{
			if ( SelectedIndex( MultiSwitch.Choices[0] ) >= names.Length )
				throw new ArgumentException( "Select another default before removing this input." );
			var slots = MultiSwitch.Inputs[..names.Length];
			foreach ( var node in document.NodeModels )
			{
				if ( node != this && node.ParameterSource != Id ) continue;
				foreach ( var port in MultiSwitch.Inputs.AsSpan( names.Length ) )
				{
					if ( node.Source( port ) != null )
						throw new ArgumentException( "Disconnect this input on the switch and its references before removing it." );
					for ( var parent = node.GroupId; parent != null; parent = document.FindGroup( parent ).GroupId )
						if ( document.FindGroup( parent ).DeclaredPorts.Any( p => p.Matches( node.Id, port ) ) )
							throw new ArgumentException( "Remove the exposed group input first." );
				}
				if ( node.ReadText( SwitchOrderField ) != null )
					node.SetSwitchRows( document, slots, node.SwitchRows( slots ) );
			}
		}
		SetText( document, "InputNames", string.Join( "|", names ) );
	}
}

internal sealed partial class SurfaceCompiler
{
	// Match the feature key written to the material, including acronym boundaries.
	private static string FeatureKey( ReadOnlySpan<char> name )
	{
		var key = new StringBuilder( "F_" );
		for ( int i = 0; i < name.Length; i++ )
		{
			if ( i > 0 && char.IsUpper( name[i] ) && (char.IsLower( name[i - 1] ) ||
				(char.IsUpper( name[i - 1] ) && i + 1 < name.Length && char.IsLower( name[i + 1] ))) )
				key.Append( '_' );
			key.Append( char.ToUpperInvariant( name[i] ) );
		}
		return key.ToString();
	}

	internal Value ChooseInput( GraphNode node, GraphNode owner )
	{
		var type = owner.MultiSwitch;
		var choice = (SwitchChoice)type.Choices[0];
		if ( choice.Error != null ) throw GraphCompileException.At( owner.Id, "InputNames", choice.Error );
		var selected = choice.Read( owner );
		var values = Array.ConvertAll( type.Inputs, port => Input( node, port ) );
		var width = values.Max( value => value.Width );
		if ( preview )
			return new( SelectChoice( owner, choice, i => values[i].As( width ) ), width );
		if ( arguments != null || graph.IsSubgraph || string.IsNullOrWhiteSpace( owner.ParameterName ) )
			return new( values[selected].As( width ), width );

		var key = GraphDocument.ValidateParameterKey( owner, owner.ParameterKey( "F_" ), "F_", false );
		var feature = FeatureKey( key.AsSpan( 2 ) );
		parameters ??= new( StringComparer.OrdinalIgnoreCase );
		if ( parameters.TryAdd( feature, owner ) )
		{
			// Zero inherits the graph default. Explicit material values keep their slot when the default changes.
			var options = string.Join( " | ", choice.Labels.Select( label => Escape( label.Name ) ) );
			var group = Escape( owner.MaterialGroup( "Parameters" ) );
			fields.AppendLine( $"    [ParameterKey( \"{key[2..]}\" ), Group( \"{group}\" ), Feature, Options( \"Graph Default | {options}\" ), Range( 0, {values.Length} )] int sg_{key};" );
		}
		else if ( parameters[feature].SharedId != owner.SharedId )
			throw GraphCompileException.At( owner.Id, "Name", $"Another parameter already uses '{feature}'." );

		var code = Work.BeginExpression();
		for ( int i = 0; i < values.Length; i++ )
			if ( i != selected ) code.Append( $"(sg_{key} == {i + 1} ? {values[i].As( width )} : " );
		return new( code.Append( values[selected].As( width ) ).Append( ')', values.Length - 1 ).ToString(), width );
	}
}
