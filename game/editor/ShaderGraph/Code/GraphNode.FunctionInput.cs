using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// The key belongs to callers. Changing the displayed name never rewires them.
	internal sealed record FunctionPort( string Name, string Label, string Type, int Order, bool? Required, string Section = null )
	{
		public string DisplayName => Label ?? Name;
	}

	private FunctionPort declaration;
	internal FunctionPort Declaration => declaration ??= new( FunctionFields.Text( data["InputName"] ),
		FunctionFields.Text( data["InputLabel"] ), data["InputType"]?.ToString() ?? "Float",
		FunctionFields.InputOrder( data ), data["IsRequired"] == null ? false : ReadFlag( data["IsRequired"] ),
		FunctionFields.Text( data["InputSection"] ) );

	internal void InitializeInput( FunctionPort port, float[] defaults )
	{
		declaration = port;
		data["InputName"] = port.Name;
		if ( port.Label != null ) data["InputLabel"] = port.Label;
		if ( port.Section != null ) data["InputSection"] = port.Section;
		data["InputType"] = port.Type;
		data["PortOrder"] = port.Order;
		if ( defaults != null ) SetOverride( FunctionSockets.EditableInput( "Default" ), new( false, [.. defaults] ) );
	}

	// The old type and its defaults form one history endpoint. Resizing publishes
	// only the final socket, even if the import also has stale defaults for its new type.
	private readonly record struct InputState( FunctionPort Port, Dictionary<string, float[]> Defaults );

	internal void ResizeInput( GraphDocument document, string type )
	{
		var previous = FunctionSockets.EditableInput( "Default" );
		var next = FunctionGraph.InputSockets( type ).EditableInput( "Default" );
		Span<float> components = stackalloc float[4];
		components.Clear();
		if ( previous != null )
		{
			ReadValues( previous, components[..previous.Width] );
			if ( previous.Width == 1 ) components.Fill( components[0] );
		}

		Dictionary<string, float[]> resized = overrides == null ? new() : new( overrides );
		if ( previous != null && HasOverride( previous ) ) resized[previous.StorageKey] = null;
		if ( next != null )
		{
			var values = components[..next.Width];
			next.Kind.ConvertDefault( values );
			resized[next.StorageKey] = next.MatchesDefault( values ) ? null : values.ToArray();
		}
		SetDeclaration( document, new( Declaration with { Type = type }, resized ) );
	}

	internal void RenameInput( GraphDocument document, string label )
	{
		if ( Declaration.DisplayName == label ) return;
		SetDeclaration( document, new( Declaration with { Label = label == Declaration.Name ? null : label }, overrides ) );
	}

	internal void SetInputSection( GraphDocument document, string section )
	{
		if ( Declaration.Section == section ) return;
		SetDeclaration( document, new( Declaration with { Section = section }, overrides ) );
	}

	internal void SetInputOrder( GraphDocument document, int order )
	{
		if ( Declaration.Order == order ) return;
		SetDeclaration( document, new( Declaration with { Order = order }, overrides ) );
	}

	private void SetDeclaration( GraphDocument document, InputState state )
	{
		fieldEdits ??= new();
		if ( !fieldEdits.TryGetValue( "InputType", out var edit ) )
		{
			edit = new DeclarationEdit( this, Declaration.Type );
			fieldEdits.Add( "InputType", edit );
			fieldEdits.Add( "InputLabel", new PortText( this, p => p.Label ) );
			fieldEdits.Add( "InputSection", new PortText( this, p => p.Section ) );
			fieldEdits.Add( "PortOrder", new OrderField( this, Declaration.Order ) );
		}
		document.History.SetSetting( document, this, (DeclarationEdit)edit, state );
	}

	private sealed class DeclarationEdit( GraphNode node, string original ) : ISetting<InputState>, IFieldEdit
	{
		public InputState Value
		{
			get => new( node.Declaration, node.overrides );
			set => (node.declaration, node.overrides) = (value.Port, value.Defaults);
		}
		public void Apply( GraphDocument document, GraphNode target, InputState value )
		{
			var previous = node.Declaration;
			Value = value;
			document.InputDeclarationChanged( target, previous );
		}

		public bool Changed => node.Declaration.Type != original;
		public bool Removed => false;
		public JsonNode Encode( JsonNode copy ) => node.Declaration.Type;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteString( key, node.Declaration.Type );
	}

	private sealed class OrderField( GraphNode node, int original ) : IFieldEdit
	{
		public bool Changed => node.Declaration.Order != original;
		public bool Removed => false;
		public JsonNode Encode( JsonNode copy ) => node.Declaration.Order;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteNumber( key, node.Declaration.Order );
	}

	private sealed class PortText( GraphNode node, Func<FunctionPort, string> read ) : IFieldEdit
	{
		private readonly string original = read( node.Declaration );
		private string Value => read( node.Declaration );
		public bool Changed => Value != original;
		public bool Removed => Value == null;
		public JsonNode Encode( JsonNode copy ) => Value;
		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => writer.WriteString( key, Value );
	}

	private ShaderInput argument;
	internal void InvalidateArgument() => argument = null;
	internal ShaderInput FunctionArgument( int index = -1 ) => argument ??= ReadArgument( index );

	// Decode a declaration once. A connected or overridden socket can still use a function
	// whose imported default is invalid, so report that error only when the default is read.
	private ShaderInput ReadArgument( int index )
	{
		var name = Declaration.Name;
		if ( string.IsNullOrWhiteSpace( name ) )
			throw GraphCompileException.At( Id, "InputName", index < 0 ? "Function input needs a socket name." : $"Function input {index + 1} needs a socket name." );
		if ( FunctionSockets.Parameters is not [var fallback] )
			throw GraphCompileException.At( Id, "InputType", $"Unsupported function input type '{Declaration.Type}'." );
		if ( fallback.TextureKind != null )
			return fallback with { Name = name, Label = Declaration.DisplayName, Section = Declaration.Section, IsFunctionArgument = true, IsRequired = true };
		if ( Declaration.Required is not {} required )
			throw GraphCompileException.At( Id, "IsRequired", "Set IsRequired to true or false on this function input." );

		float[] components = null;
		string error = null;
		try
		{
			Span<float> values = stackalloc float[4];
			var count = ReadOverride( fallback.StorageKey, name, values );
			if ( count > 0 ) components = values[..count].ToArray();
		}
		catch ( GraphCompileException e ) { error = e.Message; }
		return new ShaderInput( name, fallback.Width, fallback.Default )
		{
			Label = Declaration.DisplayName, Section = Declaration.Section, IsFunctionArgument = true, IsRequired = required,
			Kind = fallback.Kind, DragStep = fallback.Kind == NumberKind.Float ? ParameterStep : 0,
			DefaultComponents = components, DefaultError = error
		};
	}
}
