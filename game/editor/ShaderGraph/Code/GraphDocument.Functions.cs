using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	// Resolving pins during a wire drag must never reread the function file.
	internal readonly record struct Signature( NodeDefinition Definition, string Error );
	private readonly Dictionary<string, Signature> signatures = new( StringComparer.OrdinalIgnoreCase );
	// Inspecting several sockets or calls to one function reuses its validated absolute path.
	private string lastFunctionAsset, lastFunctionPath;
	internal bool HasFunctionSignature( string path ) => signatures.ContainsKey( path );

	// Only editor documents resolve live interfaces. Compiler workers use their own file snapshots.
	private Func<string, GraphDocument> resolveFunctionDraft;

	internal bool AttachFunctionDrafts( Func<string, GraphDocument> resolve )
	{
		resolveFunctionDraft = resolve;
		if ( stagePaths?.Any( path => resolve( path ) != null ) == true ) InvalidateFunctionStages();
		// The worker saw published files. Keep its pins unless a live document supersedes them.
		bool changed = false;
		foreach ( var path in signatures.Keys )
			if ( resolve( path ) is {} draft )
				changed |= RefreshSignature( path, ReadSignature( path, draft ) ) != SignatureChange.None;
		return changed;
	}
	internal long InterfaceRevision { get; private set; }
	internal long FunctionDefaultsRevision { get; private set; }
	private NodeDefinition ownInterface;

	internal enum OutputEdit { Layout, Label, Preview }

	internal void ApplyOutputs( GraphNode result, FunctionReturns ports, OutputEdit edit )
	{
		result.SetReturns( ports );
		if ( edit == OutputEdit.Preview )
		{
			// Routing only changes this viewport. Callers keep their current interface and shader.
			result.SnapshotRevision = ++nextNodeRevision;
			InvalidateConnectionTypes();
			ShaderNodeChanged?.Invoke( result.Id );
			return;
		}
		InterfaceChanged( result );
		if ( edit != OutputEdit.Label ) NotifyShaderNodeChanged( result );
	}

	private void InterfaceChanged( GraphNode node )
	{
		node.InvalidateInterface();
		node.SnapshotRevision = ++nextNodeRevision;
		ownInterface = null;
		InterfaceRevision++;
	}

	internal void InputDeclarationChanged( GraphNode node, GraphNode.FunctionPort previous )
	{
		node.InvalidateCaption();
		if ( node.Declaration.Type == previous.Type && node.Declaration.Order == previous.Order )
		{
			node.SnapshotRevision = ++nextNodeRevision;
			RefreshFunctionArgument( node );
			return;
		}
		InterfaceChanged( node );
		NotifyShaderNodeChanged( node );
	}

	// Labels and defaults leave the socket layout intact. Replace just the argument in the
	// cached declaration, leaving callers' previous signatures intact for comparison.
	private void RefreshFunctionArgument( GraphNode node )
	{
		node.InvalidateArgument();
		InterfaceRevision++;
		if ( ownInterface == null ) return;

		var input = node.FunctionArgument();
		var parameters = (ShaderInput[])ownInterface.Parameters.Clone();
		parameters[Array.IndexOf( ownInterface.Inputs, input.Name )] = input;
		ownInterface = ownInterface with { Parameters = parameters };
	}

	private NodeDefinition DescribeInterface() => ownInterface ??= FunctionGraph.DescribeInterface( this );

	public static GraphDocument CreateFunction( string input, string output, int width, float[] defaults, out string inputNode, NumberKind kind = NumberKind.Float )
	{
		var doc = Create( function: true );
		inputNode = doc.AddFunctionInput( input, width, defaults, kind ).Id;
		doc.AddFunctionOutput( output, width, inputNode, "Result", kind );
		return doc;
	}

	private GraphNode FunctionResult() => MaterialOutput is { Kind: "FunctionResult" } result
		? result : throw new InvalidDataException( "Open a function graph to edit its interface." );

	// Legacy ports store their wires on the node, alongside these structural properties.
	internal static bool ReservedPortName( string name ) => name is "_class" or "Identifier" or "Position" or "Title" or "GroupId" or "SharedId"
		or GraphNode.WireLayoutField or "SubgraphPath" or "DefaultValues" or "FunctionOutputs";

	private static void CheckPort( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) || name != name.Trim() )
			throw new ArgumentException( "Enter a socket name without leading or trailing whitespace." );
		if ( ReservedPortName( name ) )
			throw new ArgumentException( $"'{name}' is reserved by the graph format." );
	}

	private IEnumerable<GraphNode> FunctionInputs => NodeModels.Where( n => n.Kind == "SubgraphInput" );

	// A wire dropped on empty canvas creates a port immediately. Let authors rename it in Properties.
	internal string NextInputName() => UniqueName( "Input", FunctionInputs.Select( n => n.Declaration.DisplayName ).ToHashSet() );
	internal string NextOutputName() => UniqueName( "Result", FunctionResult().Returns.Declared.Select( p => p.DisplayName ).ToHashSet() );

	public GraphNode AddFunctionInput( string name, int width, float[] defaults, NumberKind kind = NumberKind.Float, string textureKind = null )
	{
		FunctionResult();
		CheckPort( name );
		if ( textureKind != null && (defaults != null || FunctionGraph.TextureKind( FunctionGraph.TextureType( textureKind ) ) != textureKind) )
			throw new ArgumentException( "Choose a texture type without a numeric default." );
		bool keyInUse = false;
		int count = 0, lastOrder = int.MinValue;
		foreach ( var existing in nodes )
		{
			if ( existing.Kind != "SubgraphInput" ) continue;
			var port = existing.Declaration;
			if ( port.DisplayName == name )
				throw new ArgumentException( $"The function already has an input named '{name}'." );
			keyInUse |= port.Name == name;
			lastOrder = Math.Max( lastOrder, port.Order );
			count++;
		}
		if ( defaults != null && (defaults.Length != width || !defaults.All( float.IsFinite )) )
			throw new ArgumentException( $"Supply {width} finite default components." );

		var type = FunctionGraph.TextureType( textureKind ) ?? InputType( width, kind );
		if ( defaults != null && kind == NumberKind.Int && !ShaderInput.ValidIntegers( defaults ) )
			throw new ArgumentException( "Supply whole numbers for integer defaults." );
		if ( defaults != null && kind == NumberKind.Bool && defaults[0] != 0 && defaults[0] != 1 )
			throw new ArgumentException( "Supply 0 or 1 for a boolean default." );

		var input = CreateNode( "SubgraphInput", null, new( -320, count * 128 ) );
		// Only a renamed socket can still own this key under a different label.
		var key = keyInUse ? UniqueName( name, FunctionInputs.Select( n => n.Declaration.Name ).ToHashSet() ) : name;
		input.InitializeInput( new( key, key == name ? null : name, type, count == 0 ? 0 : NextOrder( lastOrder ), false ), defaults );
		InsertNode( input );
		return input;
	}

	private static string InputType( int width, NumberKind kind = NumberKind.Float ) => (kind, width) switch
	{
		(NumberKind.Bool, 1) => "Bool",
		(NumberKind.Int, 1) => "Int",
		(NumberKind.Int, 2) => "Int2",
		(NumberKind.Int, 3) => "Int3",
		(NumberKind.Float, 1) => "Float",
		(NumberKind.Float, 2) => "Float2",
		(NumberKind.Float, 3) => "Float3",
		(NumberKind.Float, 4) => "Color",
		(NumberKind.Bool, _) => throw new ArgumentException( "Bool needs one component." ),
		(NumberKind.Int, _) => throw new ArgumentException( "Int needs one to three components." ),
		_ => throw new ArgumentOutOfRangeException( nameof(width), "Choose one to four components." )
	};

	/// <summary>Resize the shared default. Each caller keeps its own wire or override under the original socket key.</summary>
	public void SetFunctionInputWidth( GraphNode node, int width, NumberKind? kind = null )
	{
		FunctionResult();
		if ( node.Kind != "SubgraphInput" ) throw new ArgumentException( "Choose a function input." );
		var currentKind = FunctionGraph.Kind( node.Declaration.Type );
		var current = node.FunctionSockets.ResultWidth;
		if ( kind == null && FunctionGraph.TextureKind( node.Declaration.Type ) != null )
			throw new ArgumentException( "Texture inputs have no numeric width. Choose a numeric type first." );
		if ( current == width && (kind == null || currentKind == kind) ) return;
		SetFunctionInputType( node, InputType( width, kind ?? currentKind ) );
	}

	internal void SetFunctionInputType( GraphNode node, string type )
	{
		var width = FunctionGraph.PortWidth( type );
		var current = node.FunctionSockets.ResultWidth;
		if ( width > current && appends is { Count: > 0 } ) Widths.CheckResize( node.Id, current, width );
		node.ResizeInput( this, type );
	}

	/// <summary>Callers keep their original socket key, including legacy wires and per-call defaults.</summary>
	public void RenameFunctionInput( GraphNode node, string label )
	{
		FunctionResult();
		if ( node.Kind != "SubgraphInput" ) throw new ArgumentException( "Choose a function input." );
		if ( string.IsNullOrWhiteSpace( label ) || label != label.Trim() )
			throw GraphCompileException.At( node.Id, "InputLabel", "Enter an input name without leading or trailing whitespace." );
		foreach ( var other in nodes )
			if ( other.Kind == "SubgraphInput" && other != node && other.Declaration.DisplayName == label )
				throw GraphCompileException.At( node.Id, "InputLabel", $"Another input is already named '{label}'." );
		node.RenameInput( this, label );
	}

	/// <summary>Group inputs on the call node without changing their connection keys or argument order.</summary>
	public void SetFunctionInputSection( GraphNode node, string section )
	{
		FunctionResult();
		if ( node.Kind != "SubgraphInput" ) throw new ArgumentException( "Choose a function input." );
		node.SetInputSection( this, string.IsNullOrWhiteSpace( section ) ? null : section.Trim() );
	}

	/// <summary>Append copied ports to the interface, keeping names and relative order where possible.</summary>
	private void PreparePastedInputs( IEnumerable<JsonObject> copies )
	{
		var incoming = copies.Where( n => (string)n["_class"] == "SubgraphInput" )
			.OrderBy( FunctionFields.InputOrder ).ToArray();
		if ( incoming.Length == 0 ) return;

		var existing = FunctionInputs.Select( n => n.Declaration ).ToArray();
		var used = existing.Select( n => n.Name ).ToHashSet();
		var reserved = incoming.Select( n => Required( n, "InputName" ) ).ToHashSet();
		var labels = existing.Select( n => n.DisplayName ).ToHashSet();
		var reservedLabels = incoming.Select( FunctionFields.InputLabel ).ToHashSet();
		var order = existing.Select( n => n.Order ).DefaultIfEmpty( -1 ).Max();
		foreach ( var input in incoming )
		{
			var name = Required( input, "InputName" );
			var label = UniqueName( FunctionFields.InputLabel( input ), labels, reservedLabels );
			var key = UniqueName( name, used, reserved );
			if ( key != name ) input["InputName"] = key;
			if ( label != key ) input["InputLabel"] = label;
			else input.Remove( "InputLabel" );
			order = NextOrder( order );
			input["PortOrder"] = order;
		}
	}

	private static string UniqueName( string name, HashSet<string> used, HashSet<string> reserved = null )
	{
		if ( used.Add( name ) ) return name;
		var end = name.Length;
		while ( end > 0 && char.IsAsciiDigit( name[end - 1] ) ) end--;
		var stem = end > 0 ? name[..end] : name;
		var suffix = 2;
		string candidate;
		do { candidate = $"{stem}{suffix++}"; } while ( reserved?.Contains( candidate ) == true || !used.Add( candidate ) );
		return candidate;
	}

	private static int NextOrder( int last ) => last == int.MaxValue ? last : last + 1;

	public void RepairFunctionOutputs()
	{
		var result = FunctionResult();
		if ( result.OutputListRepair == null ) throw new ArgumentException( "The output list has no automatically repairable entries." );
		var outputs = (FunctionOutput[])result.Returns.Declared.Clone();
		var named = outputs.Select( p => p.Name ).ToHashSet();
		var used = named.Concat( result.FieldNames ).ToHashSet();
		for ( int i = 0; i < outputs.Length; i++ )
		{
			var output = outputs[i];
			if ( output.Name != null ) continue;
			// A legacy numeric name may already have a wire under its string spelling.
			var old = result.ImportedOutputName( output );
			var key = !string.IsNullOrWhiteSpace( old ) && result.Source( old ).HasValue && named.Add( old )
				? old : UniqueName( "Output", used );
			outputs[i] = output with { Name = key };
		}
		History.SetOutputs( this, result, new( result.Id, outputs, null ) );
	}

	internal void RepairFunctionOverrides( GraphNode call )
	{
		if ( call.Kind != "SubgraphNode" || call.OverrideError == null )
			throw new ArgumentException( "Choose a function call with malformed input overrides." );
		call.RepairField( this, "DefaultValues" );
	}

	private int FunctionPortWidth( string source, string socket, NodeDefinition definition )
	{
		var width = ConnectionWidth( source, socket, definition.PortWidth( socket, true ) );
		if ( width != 0 ) return width;
		throw GraphCompileException.At( source, socket, $"Could not infer the width of {definition.DisplayName}.{socket}. Check its inputs or specify a width." );
	}

	public void AddFunctionOutput( string name, int? width, string source, string socket, NumberKind? kind = null )
	{
		var node = FindNode( source );
		if ( ResolveOutput( node, ref socket, allowDefault: true, out var definition ) is { } error )
			throw new ArgumentException( error );
		var texture = ConnectedTextureKind( node, socket, out var empty );
		if ( empty != null && InputTextureKind( empty, "Input" ) != null )
			throw new ArgumentException( "Connect a texture to the reroute before adding a function output." );
		if ( texture != null && (width != null || kind != null) )
			throw new ArgumentException( "Texture outputs inherit the source type. Omit width and kind." );
		var type = FunctionGraph.TextureType( texture ) ?? OutputType( width ?? FunctionPortWidth( source, socket, definition ), kind ?? definition.PortKind( socket, true ) );
		AddFunctionOutput( name, type, new( source, socket ) );
	}

	private void AddFunctionOutput( string name, string type, OutputSocket source )
	{
		var result = FunctionResult();
		CheckPort( name );
		var existing = result.Returns.Declared;
		if ( existing.Any( p => p.DisplayName == name ) )
			throw new ArgumentException( $"The function already uses '{name}'." );

		var key = UniqueName( name, existing.Select( p => p.Name ).Concat( result.FieldNames ).ToHashSet() );
		var priority = NextOrder( existing.Select( p => p.Priority ).DefaultIfEmpty( -1 ).Max() );
		var port = new FunctionOutput( key, type, key == name ? null : name,
			Channel: null, priority, Index: -1, NewId: Guid.NewGuid().ToString() );
		History.SetOutputs( this, result, result.AddReturn( port ) );
		Connect( result.Id, key, source.Node, source.Output );
	}

	// A return is identified by its stable key. Imported duplicates describe the same wire.
	internal void RemoveFunctionOutput( string key )
	{
		var result = FunctionResult();
		if ( string.IsNullOrWhiteSpace( key ) )
			throw GraphCompileException.At( result.Id, key, "Choose a named function output." );
		if ( result.Returns.First( key ) == null )
			throw GraphCompileException.At( result.Id, key, $"Unknown function output '{key}'." );
		History.SetOutputs( this, result, result.Returns.Remove( key ) );
		if ( ReservedPortName( key ) ) return;
		if ( result.Source( key ).HasValue ) SetWire( result, key, null );
		else result.RemoveBrokenWire( this, key );
	}

	internal NodeDefinition PreviewMaterial => MaterialInputs.For( Domain, ShadingModel );

	internal string FunctionPreviewChannel( string key ) => MaterialOutput.Returns.First( key )?.Channel;

	internal void SetFunctionPreviewChannel( string key, string channel )
	{
		var result = FunctionResult();
		if ( result.Returns.Find( key ) == null )
			throw GraphCompileException.At( result.Id, key, $"Unknown function output '{key}'." );
		if ( channel != null && result.FunctionSockets.Parameter( key )?.TextureKind != null )
			throw GraphCompileException.At( result.Id, key, "Sample the texture before mapping it to a material channel." );
		if ( channel != null && !PreviewMaterial.Inputs.Contains( channel ) )
			throw GraphCompileException.At( result.Id, key, $"Choose a preview channel from {string.Join( ", ", PreviewMaterial.Inputs )}." );

		if ( channel == "PositionOffset" && result.Source( key ) is {} source && TraceSockets( source, Domain, vertex: true ) is {} reason )
			throw new GraphCompileException( reason );

		History.SetOutputs( this, result, result.Returns.MapChannel( key, channel ), OutputEdit.Preview );
	}

	private static string OutputType( int width, NumberKind kind ) => kind != NumberKind.Float ? InputType( width, kind ) : width switch
	{
		1 => "Single", 2 => "Vector2", 3 => "Vector3", 4 => "Vector4",
		_ => throw new ArgumentOutOfRangeException( nameof(width), "Choose one to four components." )
	};

	/// <summary>Keep the return key, wire, preview mapping and any imported metadata intact.</summary>
	public void SetFunctionOutputWidth( string key, int width, NumberKind? kind = null )
	{
		var result = FunctionResult();
		if ( result.Returns.Find( key ) is not {} port )
			throw GraphCompileException.At( result.Id, key, $"Unknown function output '{key}'." );
		if ( kind == null && FunctionGraph.TextureKind( port.Type ) != null )
			throw new ArgumentException( "Texture outputs have no numeric width. Choose a numeric type first." );
		if ( port.Width == width && (kind == null || port.Kind == kind) ) return; // Keep legacy spellings such as Color.
		History.SetOutputs( this, result, result.Returns.Replace( port with { Type = OutputType( width, kind ?? port.Kind ) } ) );
	}

	internal void SetFunctionOutputType( FunctionOutput port, string type )
	{
		if ( FunctionGraph.TextureKind( type ) == null )
		{
			SetFunctionOutputWidth( port.Name, FunctionGraph.PortWidth( type ), FunctionGraph.Kind( type ) );
			return;
		}

		var result = FunctionResult();
		History.SetOutputs( this, result, result.Returns.Replace( port with { Type = type, Channel = null } ) );
	}

	public void RenameFunctionOutput( string key, string label )
	{
		var result = FunctionResult();
		var outputs = result.Returns;
		if ( outputs.First( key ) is not {} port )
			throw GraphCompileException.At( result.Id, key, $"Unknown function output '{key}'." );
		if ( string.IsNullOrWhiteSpace( label ) || label != label.Trim() )
			throw GraphCompileException.At( result.Id, key, "Enter an output name without leading or trailing whitespace." );
		if ( port.DisplayName == label ) return;
		foreach ( var other in outputs.Declared )
			if ( other.DisplayName == label )
				throw GraphCompileException.At( result.Id, key, $"Another output is already named '{label}'." );
		History.SetOutputs( this, result, outputs.Replace( port with { Label = label == key ? null : label } ), OutputEdit.Label );
	}

	private string CachedFunctionPath( string asset )
	{
		if ( asset == null || asset != lastFunctionAsset )
		{
			lastFunctionPath = ResolveFunctionPath( asset );
			lastFunctionAsset = asset;
		}
		return lastFunctionPath;
	}

	internal bool CallsFunction( GraphNode node, string path )
	{
		if ( node?.Kind != "SubgraphNode" ) return false;
		try { return string.Equals( CachedFunctionPath( node.FunctionPath ), path, StringComparison.OrdinalIgnoreCase ); }
		catch ( Exception e ) when ( IsFunctionReadError( e ) ) { return false; }
	}

	private Signature FunctionSignature( string asset )
	{
		var path = CachedFunctionPath( asset );
		// A failed import has no pins. Keep that result until the asset changes or the user adds it again.
		if ( signatures.TryGetValue( path, out var cached ) ) return cached;
		if ( stageDocuments != null )
			return signatures[path] = ReadSignature( path, open: ReadStageDocument );
		return signatures[path] = ReadSignature( path, resolveFunctionDraft?.Invoke( path ) );
	}

	internal static string ResolveFunctionPath( string asset ) =>
		asset?.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) == true ? GraphAssets.Resolve( asset )
			: throw new InvalidDataException( "Choose a shader function (.shdrfunc)." );

	internal static Signature ReadSignature( string path, IShaderGraph draft = null, Func<string, IShaderGraph> open = null )
	{
		try
		{
			var function = draft ?? open?.Invoke( path ) ?? GraphAssets.ReadShaderGraph( path );
			return new( function is GraphDocument doc ? doc.DescribeInterface() : FunctionGraph.DescribeInterface( function ), null );
		}
		catch ( Exception e ) when ( IsFunctionReadError( e ) )
		{
			var message = e is FileNotFoundException or DirectoryNotFoundException ? "Function file is missing." : e.Message;
			return new( null, $"{Path.GetFileName( path )}: {message}" );
		}
	}

	internal enum SignatureChange { None, Defaults, Properties, Widths, Ports }

	/// <summary>Only new, removed or reordered sockets require rebuilding a call.</summary>
	public SignatureChange RefreshSignature( string path, Signature? shared = null )
	{
		if ( !signatures.TryGetValue( path, out var cached ) ) return default;
		InvalidateConnectionTypes();
		var previous = cached.Definition;
		var signature = shared ?? ReadSignature( path, resolveFunctionDraft?.Invoke( path ) );
		signatures[path] = signature;
		var next = signature.Definition;
		// Unresolved calls show the import error on the canvas and in the inspector.
		if ( next == null || previous == null )
			return next != previous || cached.Error != signature.Error ? SignatureChange.Ports : SignatureChange.None;
		if ( previous.Title != next.Title || !previous.Inputs.SequenceEqual( next.Inputs ) || !previous.Outputs.SequenceEqual( next.Outputs ) )
			return SignatureChange.Ports;
		if ( previous.TextureOutputs != null || next.TextureOutputs != null )
			foreach ( var output in next.Outputs )
				if ( previous.TextureOutput( output ) != next.TextureOutput( output ) ) return SignatureChange.Ports;
		for ( int i = 0; i < next.Parameters.Length; i++ )
			if ( previous.Parameters[i].TextureKind != next.Parameters[i].TextureKind ) return SignatureChange.Ports;
		if ( !previous.InputWidths.SequenceEqual( next.InputWidths ) || !previous.OutputWidths.SequenceEqual( next.OutputWidths ) )
			return SignatureChange.Widths;

		if ( !previous.ReturnKinds.SequenceEqual( next.ReturnKinds ) ) return SignatureChange.Ports;

		bool properties = previous.Description != next.Description;
		bool defaults = false;
		for ( int i = 0; i < next.Parameters.Length; i++ )
		{
			var a = previous.Parameters[i];
			var b = next.Parameters[i];
			if ( a.Kind != b.Kind || a.TextureInput?.Kind != b.TextureInput?.Kind ) return SignatureChange.Ports;
			properties |= a.DragStep != b.DragStep || a.Label != b.Label || a.Section != b.Section ||
				a.IsRequired != b.IsRequired || a.DefaultError != b.DefaultError;
			defaults |= a.Default != b.Default || !GraphNumbers.SameBits( a.DefaultComponents.Span, b.DefaultComponents.Span );
		}
		foreach ( var key in previous.Outputs )
			properties |= previous.PortLabel( key, true ) != next.PortLabel( key, true );
		if ( defaults ) FunctionDefaultsRevision++;
		if ( properties ) return SignatureChange.Properties;
		return defaults ? SignatureChange.Defaults : SignatureChange.None;
	}

	internal static bool IsFunctionReadError( Exception e ) =>
		e is GraphCompileException or IOException or InvalidDataException or ArgumentException or InvalidOperationException or JsonException;

	public NodeDefinition Describe( GraphNode node ) => Describe( node, out _ );

	public NodeDefinition Describe( GraphNode node, out string error )
	{
		error = null;
		var kind = node.RequireKind();
		if ( kind == "Result" )
			return MaterialInputs.For( Domain, ShadingModel );
		if ( kind == "MultiSwitchReference" && node.ParameterSource is {} id && FindNodeOrDefault( id ) is { Kind: "MultiSwitch" } owner )
			return owner.SwitchReference;
		if ( kind != "SubgraphNode" ) return FunctionGraph.Describe( node, kind );
		// A missing or broken dependency must still allow its caller to open for repair.
		try
		{
			var signature = FunctionSignature( node.FunctionPath );
			error = signature.Error;
			return signature.Definition;
		}
		catch ( Exception e ) when ( IsFunctionReadError( e ) ) { error = e.Message; return null; }
	}

	internal readonly record struct FunctionReference( string Path, NodeDefinition Definition );

	private string BindFunction( FunctionReference function )
	{
		signatures[function.Path] = new( function.Definition, null );
		return Path.GetRelativePath( Sandbox.Project.Current.GetAssetsPath(), function.Path ).Replace( Path.DirectorySeparatorChar, '/' );
	}

	public GraphNode AddFunction( FunctionReference function, Vector2 position, string group = null )
	{
		var node = CreateNode( "SubgraphNode", group, position );
		node.Data["SubgraphPath"] = GraphNode.FunctionAsset( BindFunction( function ) );
		InsertNode( node );
		return node;
	}

	/// <summary>Retarget existing calls together, preserving their IDs, wires and per-call overrides.</summary>
	public void ReplaceFunction( FunctionReference function, string[] ids )
	{
		if ( ids == null || ids.Length == 0 ) throw new ArgumentException( "Select at least one function call." );
		var replacement = function.Definition;
		var targets = ids.ToHashSet();
		var calls = targets.Select( FindNode ).ToArray();
		foreach ( var call in calls )
		{
			if ( call.Kind != "SubgraphNode" ) throw new ArgumentException( "Select function calls only." );
			foreach ( var (key, source) in call.Inputs )
				if ( source.Output != null ) CheckInput( call, key, "connected wire" );
			foreach ( var key in call.FunctionOverrides() ) CheckInput( call, key, "saved override" );
		}
		foreach ( var wire in Wires() )
			if ( wire.Output != null && targets.Contains( wire.Source ) && !replacement.Outputs.Contains( wire.Output ) )
				throw GraphCompileException.At( wire.Target, wire.Input,
					$"The replacement function has no output named '{wire.Output}', connected to {wire.Target}.{wire.Input}." );

		// Two calls can feed the same Append through different paths. Check their combined effect.
		var before = AppendOverflows;
		var asset = BindFunction( function );
		foreach ( var call in calls ) call.SetFunctionPath( this, asset );
		CheckAppendWidths( before, "Replacement" );

		void CheckInput( GraphNode call, string name, string binding )
		{
			if ( !replacement.Inputs.Contains( name ) )
				throw GraphCompileException.At( call.Id, name, $"The replacement function has no input named '{name}'. {call.Id}.{name} has a {binding}." );
		}
	}
}
