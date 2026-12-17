using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	// Absent keys keep the original field, including its spelling and position.
	// A null value explicitly removes an override and follows the declared default.
	private Dictionary<string, float[]> overrides;
	internal readonly record struct SavedInput( bool Imported, float[] Values );

	internal SavedInput CaptureInput( ShaderInput input ) =>
		overrides != null && overrides.TryGetValue( input.OverrideKey, out var values ) ? new( false, values ) : new( true, null );

	internal void SetOverride( ShaderInput input, SavedInput state )
	{
		if ( state.Imported ) overrides?.Remove( input.OverrideKey );
		else (overrides ??= new())[input.OverrideKey] = state.Values;
	}

	private Dictionary<string, float[]> CaptureOverrides( bool editing )
	{
		if ( overrides is not { Count: > 0 } ) return null;
		var copy = new Dictionary<string, float[]>( overrides );
		if ( editing )
			foreach ( var (key, values) in overrides )
				if ( values != null ) copy[key] = (float[])values.Clone();
		return copy;
	}

	// The editing document and all its compiler snapshots share the imported numbers.
	// Edits live in overrides, so undo can always return to the exact asset value.
	private readonly record struct ImportedInput( float[] Components, string Error = null );
	private Dictionary<string, ImportedInput> importedInputs;

	private ImportedInput DecodeInput( string name, JsonNode value )
	{
		Span<float> components = stackalloc float[4];
		try
		{
			int count = GraphNumbers.ReadComponents( Id, name, value, components );
			return new( components[..count].ToArray() );
		}
		catch ( GraphCompileException e )
		{
			// An invalid default matters only when the shader reads that socket.
			return new( null, e.Message );
		}
	}

	// Cache an empty result on the editor node so future snapshots skip decoding too.
	private static readonly Dictionary<string, ImportedInput> noDefaults = new();

	private Dictionary<string, ImportedInput> ReadImportedInputs( NodeDefinition definition )
	{
		Dictionary<string, ImportedInput> result = null;
		if ( definition.Parameters != null )
			foreach ( var input in definition.Parameters )
				if ( data[input.StorageKey] is {} value )
					(result ??= new())[input.StorageKey] = DecodeInput( input.Name, value );

		// A few legacy inputs have a saved default without an editable parameter.
		foreach ( var port in definition.Inputs )
		{
			if ( definition.Parameter( port ) != null ) continue;
			var key = NodeCatalog.DefaultKey( port );
			if ( data[key] is {} value ) (result ??= new())[key] = DecodeInput( port, value );
		}
		return result ?? noDefaults;
	}

	// A call may outlive a change to its function signature. Keep every supplied component.
	private bool invalidOverrides;
	private void CaptureArguments()
	{
		if ( importedInputs != null || data["DefaultValues"] is not JsonObject arguments ) return;
		importedInputs = new( arguments.Count );
		foreach ( var (name, value) in arguments )
			if ( value != null ) importedInputs.Add( name, DecodeInput( name, value ) );
	}

	internal int ReadInputDefault( string port, Span<float> components ) =>
		ReadOverride( NodeCatalog.DefaultKey( port ), port, components );

	internal string OverrideError => invalidOverrides || data?["DefaultValues"] is not (null or JsonObject)
		? "Function input overrides must be stored by socket name. Restore the function defaults to repair this call." : null;

	private JsonObject InputFields => Kind != "SubgraphNode" ? data : data?["DefaultValues"] switch
	{
		null => null,
		JsonObject overrides => overrides,
		_ => throw GraphCompileException.At( Id, "DefaultValues", OverrideError )
	};

	internal IEnumerable<string> FunctionOverrides()
	{
		var imported = data["DefaultValues"] as JsonObject;
		if ( imported != null )
			foreach ( var (key, _) in imported )
				if ( overrides == null || !overrides.TryGetValue( key, out var value ) || value != null ) yield return key;
		if ( overrides != null )
			foreach ( var (key, value) in overrides )
				if ( value != null && imported?.ContainsKey( key ) != true ) yield return key;
	}

	internal bool HasOverride( ShaderInput input )
	{
		var key = input.OverrideKey;
		if ( overrides?.TryGetValue( key, out var values ) == true ) return values != null;
		return importedInputs?.ContainsKey( key ) == true || InputFields?[key] != null;
	}

	internal int ReadOverride( ShaderInput input, Span<float> destination ) =>
		ReadOverride( input.OverrideKey, input.Name, destination );

	private int ReadOverride( string key, string port, Span<float> destination )
	{
		if ( overrides?.TryGetValue( key, out var inputValue ) != true )
		{
			if ( importedInputs?.TryGetValue( key, out var saved ) != true )
				return InputFields?[key] is {} value ? GraphNumbers.ReadComponents( Id, port, value, destination ) : 0;
			if ( saved.Error != null ) throw GraphCompileException.At( Id, port, saved.Error );
			inputValue = saved.Components;
		}
		if ( inputValue == null ) return 0;
		inputValue.AsSpan( 0, Math.Min( inputValue.Length, destination.Length ) ).CopyTo( destination );
		return inputValue.Length;
	}

	// A valid edit can repair an unreadable import. Undo still restores the original field.
	internal float[] CaptureComponents( ShaderInput input )
	{
		// A committed buffer already has the right shape unless a function changed its signature.
		if ( overrides != null && overrides.TryGetValue( input.OverrideKey, out var saved ) && saved?.Length == input.Width )
			return saved;
		var components = new float[input.Width];
		return TryReadValues( input, components ) ? components : null;
	}

	// Legacy outputs stored even untouched defaults. Compare the resolved value without
	// removing the original field or hiding a malformed value from shader validation.
	internal bool UsesDefault( ShaderInput input )
	{
		Span<float> values = stackalloc float[input.Width];
		return TryReadValues( input, values ) && input.MatchesDefault( values );
	}

	private bool TryReadValues( ShaderInput input, Span<float> destination )
	{
		try { ReadValues( input, destination ); return true; }
		catch ( GraphCompileException ) { return false; }
	}

	internal void ReadValues( ShaderInput input, Span<float> destination ) =>
		input.Resolve( Id, destination, ReadOverride( input, destination ) );
}
