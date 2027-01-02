using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Sandbox;

namespace Editor.ShaderGraph;

/// <summary>Discover a static ShaderFunction or ShaderIntrinsic factory. Supply an existing asset type name to open graphs that use it.</summary>
[AttributeUsage( AttributeTargets.Method )]
public sealed class ShaderNodeAttribute( string assetName = null ) : Attribute
{
	public string AssetName { get; } = assetName;

	/// <summary>Restrict a node that requires a particular set of shader inputs. Defaults to all domains.</summary>
	public NodeDomain Domain { get; set; }

	/// <summary>Identical calls may share a result. Set only for deterministic operations with no side effects.</summary>
	public bool IsPure { get; set; }
}

/// <summary>Texture resources accepted by a shader function.</summary>
public enum ShaderTextureType { Texture2D, TextureCube, Texture3D, Texture2DArray }

/// <summary>A numeric socket, a Slang expression evaluated at the call site or a texture resource.</summary>
public sealed record ShaderInput( string Name, int Width, string Default = "0", string DefaultKey = null )
{
	/// <summary>Require a texture argument. Give output a name to also expose the same resource without sampling it.</summary>
	public static ShaderInput Texture( string name, ShaderTextureType type, string output = null )
	{
		if ( !Enum.IsDefined( type ) ) throw new ArgumentOutOfRangeException( nameof(type) );
		return new( name, 0, "" ) { TextureKind = NodeCatalog.ImageKind( type.ToString() ), IsRequired = true, ForwardAs = output };
	}

	internal string ForwardAs { get; init; }

	/// <summary>Declare an editable vector socket whose width follows the supplied components.</summary>
	public ShaderInput( string name, float[] components, string defaultKey = null )
		: this( name, components?.Length ?? 0, DefaultKey: defaultKey )
	{
		if ( components is not { Length: >= 2 and <= 4 } || !components.All( float.IsFinite ) )
			throw new ArgumentException( "Supply two to four finite components for a vector socket.", nameof(components) );
		Default = GraphNumbers.FormatComponents( components );
		DefaultComponents = components.ToArray();
	}

	/// <summary>Group related inputs under a collapsible heading. Leave unset for primary controls.</summary>
	public string Section { get; init; }
	public string Label { get; init; } = Name;
	/// <summary>Explain what to connect here, including the units or expected range.</summary>
	public string Description { get; init; }
	/// <summary>Present a three-component shader input as an RGB color in the editor.</summary>
	public bool IsRgb { get; init; }
	/// <summary>Edit unplugged components as non-negative integers. Connected values retain their precision.</summary>
	public bool IsIndex { get; init; }
	internal int? MaxIndex { get; init; }
	/// <summary>Increment when scrubbing an unplugged value. Zero uses continuous adjustment. Indices always step by one.</summary>
	public float DragStep { get => IsInteger ? 1 : field; init; }

	internal const string UvDescription = "2D coordinates. Leave empty to use the primary UVs.";
	/// <summary>Declare a coordinate input that defaults to the primary UVs.</summary>
	public static ShaderInput Uv( string name = "Coords" ) => new( name, 2, "i.Uv" ) { Description = UvDescription };

	/// <summary>Declare a three-channel color socket with a native picker and an inline swatch.</summary>
	public static ShaderInput Rgb( string name, string defaultValue = "0" ) => new( name, 3, defaultValue ) { IsRgb = true };
	internal bool IsEditable => Width > 0 && NumericDefault.HasValue;
	internal string StorageKey { get; } = DefaultKey ?? "Default" + Name;
	internal string OverrideKey => IsFunctionArgument ? Name : StorageKey;
	// Shared socket declarations can be read concurrently by preview and save jobs.
	// Resolve scalar defaults once, including a vector splat for a wider socket.
	private readonly (float? Value, string Code) fallback = ParseDefault( Default, Width );
	internal float? NumericDefault => fallback.Value;
	// Match the shader when displaying older stock node values without changing the saved value or wire type.
	internal Func<float, float> IntegerDisplay { get; init; }
	internal bool IsInteger => IsIndex || Kind == NumberKind.Int || IntegerDisplay != null;

	internal static bool ValidIntegers( ReadOnlySpan<float> values, bool nonNegative = false )
	{
		foreach ( var value in values )
			if ( !float.IsInteger( value ) || value < (nonNegative ? 0 : int.MinValue) || value >= int.MaxValue )
				return false;
		return true;
	}
	internal string DefaultCode => fallback.Code;

	private static (float?, string) ParseDefault( string text, int width )
	{
		if ( !float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) || !float.IsFinite( number ) )
			return (null, text);

		return (number, new SurfaceCompiler.Value( SurfaceCompiler.Number( number ) ).As( width ));
	}

	// A function call stores explicit overrides together. An absent override follows the asset.
	internal bool IsRequired { get; init; }
	internal bool IsFunctionArgument { get; init; }
	internal GraphNode TextureInput { get; init; }
	internal string TextureKind { get; init; }
	internal NumberKind Kind { get; init; }
	internal string SlangType => TextureKind switch
	{
		"TextureSampler" => "Texture2D",
		{} kind => kind,
		_ => Kind.SlangType( Width )
	};
	internal string DefaultError { get; init; }
	/// <summary>Require the authored vector to match Width. Other inputs accept scalar splats or resize vectors.</summary>
	internal string ExactWidthError { get; init; }
	internal ReadOnlyMemory<float> DefaultComponents { get; init; }

	// Signed zero is observable in Slang. Discard an override only for an exact match.
	internal bool MatchesDefault( ReadOnlySpan<float> values )
	{
		var bits = MemoryMarshal.Cast<float, int>( values );
		return DefaultComponents.IsEmpty
			? !bits.ContainsAnyExcept( BitConverter.SingleToInt32Bits( NumericDefault.Value ) )
			: bits.SequenceEqual( MemoryMarshal.Cast<float, int>( DefaultComponents.Span ) );
	}

	/// <summary>Resolve omitted defaults and fit the authored components to the socket.
	/// A splat fills the control and preview while the final shader can emit a scalar literal.</summary>
	internal int Resolve( string nodeId, Span<float> values, int count )
	{
		if ( count == 0 )
		{
			if ( DefaultError != null ) throw GraphCompileException.At( nodeId, Name, DefaultError );
			var defaults = DefaultComponents.Span;
			if ( defaults.IsEmpty )
			{
				values.Fill( NumericDefault.Value );
				return 1;
			}
			count = defaults.Length;
			defaults[..Math.Min( count, values.Length )].CopyTo( values );
		}
		else if ( count != Width && ExactWidthError != null )
			throw GraphCompileException.At( nodeId, Name, ExactWidthError );

		if ( count == 1 )
		{
			if ( MaxIndex is int max ) values[0] = Math.Clamp( values[0], 0, max );
			values.Fill( values[0] );
			return 1;
		}
		if ( count < values.Length ) values[count..].Clear();
		return values.Length;
	}
}

/// <summary>Node declarations are bound once at discovery and hotload.</summary>
public abstract record ShaderOperation
{
	/// <summary>Socket name used by saved connections and the node picker.</summary>
	public string Output { get; init; } = "Result";

	/// <summary>Optional help keyed by output socket name, including individual channels.</summary>
	public Dictionary<string, string> OutputDescriptions { get; init; }

	/// <summary>Set when the operation samples the post-process scene color directly in Slang.
	/// A wired Scene Color node already declares that dependency.</summary>
	public bool ReadsSceneColor { get; init; }

	/// <summary>The operation uses pixel derivatives such as ddx, ddy or fwidth.</summary>
	public bool UsesScreenDerivatives { get; init; }

	internal abstract NodeDefinition Define( string name, DisplayInfo display );

	// Wires, their unplugged values and settings share the node's serialized object.
	internal string[] InputNames( ShaderInput[] inputs, ShaderToggle toggle = null, ShaderChoice choice = null )
	{
		ArgumentNullException.ThrowIfNull( inputs );
		if ( string.IsNullOrWhiteSpace( Output ) ) throw new ArgumentException( "Give the output socket a name." );
		var keys = new HashSet<string>( StringComparer.Ordinal ) { "_class", "Identifier", "Position", "GroupId" };
		void AddKey( string key )
		{
			if ( string.IsNullOrWhiteSpace( key ) || !keys.Add( key ) )
				throw new ArgumentException( $"Node field '{key}' needs a unique, nonempty name." );
		}
		foreach ( var input in inputs )
		{
			if ( input == null || (input.TextureKind == null && input.Width is < 1 or > 4) )
				throw new ArgumentException( $"Input '{input?.Name}' needs one to four components." );
			if ( input.IsRgb && input.Width != 3 )
				throw new ArgumentException( $"RGB input '{input.Name}' needs three components." );
			if ( input.IsIndex && (input.Width > 3 || input.NumericDefault is not float index ||
				!ShaderInput.ValidIntegers( input.DefaultComponents.IsEmpty ? [index] : input.DefaultComponents.Span, true )) )
				throw new ArgumentException( $"Index input '{input.Name}' needs a non-negative integer default." );
			AddKey( input.Name );
			AddKey( input.StorageKey );
		}
		if ( toggle != null ) AddKey( toggle.Name );
		if ( choice != null ) AddKey( choice.Name );
		return inputs.Select( p => p.Name ).ToArray();
	}
}

/// <summary>A typed Slang function. Only reachable functions are emitted, once per shader.</summary>
public sealed record ShaderFunction( int Width, ShaderInput[] Inputs, string Body, string Module = null ) : ShaderOperation
{
	/// <summary>Optional scalar sockets for a vector result, for example "XY" or "RGB".</summary>
	public string Channels { get; init; }

	/// <summary>A void function writes all of its output sockets in a single call.</summary>
	internal (string Name, int Width, NumberKind Kind)[] OutParameters { get; init; }

	internal NumberKind ResultKind { get; init; }

	internal override NodeDefinition Define( string name, DisplayInfo display )
	{
		if ( OutParameters == null && Width is < 1 or > 4 ) throw new ArgumentException( $"Output '{Output}' needs one to four components." );
		if ( OutParameters?.Length != 0 && string.IsNullOrWhiteSpace( Body ) ) throw new ArgumentException( "Supply a Slang function body." );
		string[] outputs = [Output];
		int[] widths = null;
		if ( OutParameters != null )
		{
			outputs = OutParameters.Select( p => p.Name ).ToArray();
			widths = OutParameters.Select( p => p.Width ).ToArray();
		}
		else if ( Channels != null )
		{
			if ( Width < 2 || (Channels != "XYZW"[..Width] && Channels != "RGBA"[..Width]) )
				throw new ArgumentException( $"Declare one XYZW or RGBA channel per component of '{Output}'." );
			if ( Output is { Length: 1 } && Channels.Contains( Output[0] ) )
				throw new ArgumentException( $"Output '{Output}' already names a component." );
			outputs = [Output, .. Channels.Select( c => c.ToString() )];
			widths = [Width, .. Enumerable.Repeat( 1, Width )];
		}
		var inputNames = InputNames( Inputs, Toggle, Choice );
		// Texture arguments bind the resource directly. Traversing the sample would also read its UVs.
		Func<string, SocketReads> reads = null;
		ShaderInput[] textures = null;
		if ( Inputs.Any( p => p.TextureKind != null ) )
		{
			var values = Inputs.Where( p => p.TextureKind == null ).Select( p => p.Name ).ToArray();
			textures = Inputs.Where( p => p.ForwardAs != null ).ToArray();
			foreach ( var input in textures )
			{
				var port = input.ForwardAs;
				if ( string.IsNullOrWhiteSpace( port ) || outputs.Contains( port ) || inputNames.Contains( port ) )
					throw new ArgumentException( $"Choose a unique texture output name for '{input.Name}'." );
				widths = [.. widths ?? [Width], 0];
				outputs = [.. outputs, port];
			}
			reads = _ => new( values );
		}
		var declaration = Declaration( name );
		return new( name, inputNames, outputs, (c, node, _) => c.Call( name, this, declaration, node ),
			ResultWidth: Width, Parameters: Inputs, Category: display.Group ?? "Math", Title: display.Name,
			Aliases: display.Alias, InputWidths: Inputs.Select( p => p.Width ).ToArray(), OutputWidths: widths, Toggle: Toggle )
		{
			Choices = Choice == null ? [] : [Choice], ComponentSource = Channels == null ? null : Output,
			Reads = reads, WritesOutputs = OutParameters != null, TextureOutputs = textures,
			ReturnKinds = OutParameters?.Select( p => p.Kind ).ToArray() ?? (ResultKind == NumberKind.Float ? null : [ResultKind]),
			Slang = CustomSignature == null ? null : (CustomSignature, declaration)
		};
	}

	internal string CustomSignature { get; init; }
	internal string[] Includes { get; init; }
	// Keep authored names and overloads out of the global scope of engine and included shaders.
	internal const string CustomNamespace = "ShaderGraph";

	internal string Declaration( string name )
	{
		var parameters = Inputs.Select( p => $"{p.SlangType} {p.Name}" );
		if ( OutParameters != null )
			parameters = parameters.Concat( OutParameters.Select( p => $"out {p.Kind.SlangType( p.Width )} {p.Name}" ) );
		if ( Toggle is {} setting ) parameters = parameters.Append( $"bool {setting.Name}" );
		if ( Choice is {} choice ) parameters = parameters.Append( $"int {choice.Name}" );
		var body = Body.ReplaceLineEndings( "\n    " );
		var result = OutParameters == null ? ResultKind.SlangType( Width ) : "void";
		var symbol = CustomSignature == null ? $"sg_{name}" : name;
		var declaration = $"{result} {symbol}( {string.Join( ", ", parameters )} )\n{{\n    {body}\n}}";
		return CustomSignature == null ? declaration : $"namespace {CustomNamespace}\n{{\n{declaration}\n}}";
	}

	/// <summary>An optional boolean argument, editable live in previews and constant in the saved shader.</summary>
	public ShaderToggle Toggle { get; init; }

	/// <summary>An enum setting passed to the function as its zero-based option index.</summary>
	public ShaderChoice Choice { get; init; }
}


/// <summary>A boolean node setting that specializes on save and uses a live attribute in previews.</summary>
public sealed record ShaderToggle( string Name, bool Default )
{
	/// <summary>Help shown beside the switch in Properties.</summary>
	public string Description { get; init; }

	internal bool Read( GraphNode node ) => node.Selected( this ) ??
		throw GraphCompileException.At( node.Id, Name, $"Set {Name} to true or false." );
}
