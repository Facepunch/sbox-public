using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sandbox.ShaderCompiler.Slang;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// What the compiler owns in an author's module: its surface and <c>[Material]</c> structs and the values the
/// engine binds. Their attribute lists are read by <see cref="ShaderDeclaration"/> and blanked for Slang; their
/// <c>Texture2D</c> fields become <c>MaterialTexture2D</c>, a bindless slot a record can hold (a struct of descriptors can't
/// be loaded from a buffer), so authors write <c>Texture2D Color;</c> and <c>i.Sample( Color, ... )</c> works either way
/// (<c>TextureCube</c> fields become <c>MaterialTextureCube</c> the same way); every field is public. A surface without
/// <c>typealias Varyings</c> gets <c>NoVaryings</c>. Values the engine binds become annotated globals. Lines are kept.
/// </summary>
internal static partial class MaterialSource
{
	/// <summary>
	/// The text Slang compiles for <paramref name="declaration"/>. Use <see cref="ShaderDeclaration.Source"/>, made once.
	/// </summary>
	internal static string Rewrite( ShaderDeclaration declaration )
	{
		var text = declaration.Text;
		var bare = declaration.Bare;
		var edits = new List<(int Start, int Length, string Text)>();
		void Blank( int start, int end )
		{
			var blank = new StringBuilder( end - start );
			for ( int i = start; i < end; i++ ) blank.Append( text[i] is '\r' or '\n' ? text[i] : ' ' );
			edits.Add( (start, end - start, blank.ToString()) );
		}

		// A value the engine binds, as an annotated global in place of its declaration (its newlines kept after it)
		string Global( WrittenMember member, int start )
		{
			var (type, name, _, _, _, _) = member.Field.Value;
			var annotations = declaration.Annotated.TryGetValue( member.Start, out var a ) ? a : "";
			var global = new StringBuilder();
			global.Append( type ).Append( ' ' ).Append( name ).Append( " < " ).Append( annotations ).Append( ">;" );
			for ( int i = start; i < member.End; i++ )
			{
				if ( text[i] == '\n' ) global.Append( text[i - 1] == '\r' ? "\r\n" : "\n" );
			}

			return global.ToString();
		}

		foreach ( var global in declaration.EngineGlobals )
		{
			var start = global.Lists.Count > 0 ? global.Lists[0].Open : global.Start;
			edits.Add( (start, global.End - start, Global( global, start )) );
		}

		// A layer struct's members are material fields too: their attribute lists blanked, textures made slots, all public
		foreach ( var layer in declaration.Materials.SelectMany( m => m.LayerStructs ).Distinct() )
		{
			foreach ( var member in layer.Members.Where( m => m.Field is not null ) )
			{
				foreach ( var list in member.Lists ) Blank( list.Open, list.Close + 1 );
				var (type, _, typeIndex, typeLength, isPublic, declarationIndex) = member.Field.Value;
				if ( MaterialTextureType( type ) is { } slot ) edits.Add( (typeIndex, typeLength, slot) );
				if ( !isPublic ) edits.Add( (declarationIndex, 0, "public ") );
			}
		}

		foreach ( var material in declaration.Materials )
		{
			foreach ( var list in material.Lists ) Blank( list.Open, list.Close + 1 );

			// The struct's engine-bound fields become globals ahead of it, on its first line
			var globals = new StringBuilder();
			if ( material.IsSurface && material.VaryingsType is null ) edits.Add( (material.Open + 1, 0, " public typealias Varyings = NoVaryings;") );
			foreach ( var member in material.Members )
			{
				if ( member.Field is null )
				{
					// typealias Varyings and VertexInput are public, for the hooks' signatures the instance file checks
					var head = bare[member.Start..member.End].TrimStart();
					if ( !member.HasBody && head.StartsWith( "typealias", StringComparison.Ordinal ) ) edits.Add( (member.Start, 0, "public ") );
					continue;
				}

				var (type, name, typeIndex, typeLength, isPublic, declarationIndex) = member.Field.Value;
				if ( member.Attributes.Any( SurfaceVocabulary.BindsGlobal ) )
				{
					var (g, _, _, _, _, _) = member.Field.Value;
					var annotations = declaration.Annotated.TryGetValue( member.Start, out var a ) ? a : "";
					globals.Append( g ).Append( ' ' ).Append( name ).Append( " < " ).Append( annotations ).Append( ">; " );
					Blank( member.Lists.Count > 0 ? member.Lists[0].Open : member.Start, member.End );
					continue;
				}

				foreach ( var list in member.Lists ) Blank( list.Open, list.Close + 1 );
				if ( MaterialTextureType( type ) is { } rewritten ) edits.Add( (typeIndex, typeLength, rewritten) );
				if ( !isPublic ) edits.Add( (declarationIndex, 0, "public ") );
			}

			if ( globals.Length > 0 ) edits.Add( (material.Lists.Count > 0 ? material.Lists[0].Open : material.HeadIndex, 0, globals.ToString()) );
		}

		var result = new StringBuilder( text );
		foreach ( var (start, length, replacement) in edits.OrderByDescending( e => e.Start ).ThenByDescending( e => e.Length ) )
		{
			result.Remove( start, length );
			result.Insert( start, replacement );
		}

		var rewrittenText = result.ToString();
		foreach ( var material in declaration.Materials ) rewrittenText = PublicVaryings( rewrittenText, material.VaryingsType );
		return rewrittenText;
	}

	/// <summary>The slot type a material field of texture type <paramref name="type"/> becomes, or null for any other.</summary>
	static string MaterialTextureType( string type ) => type switch
	{
		"Texture2D" or "Rma" => "MaterialTexture2D",
		"TextureCube" => "MaterialTextureCube",
		_ when type.StartsWith( "Texture2D<", StringComparison.Ordinal ) => "MaterialTexture2D",
		_ when type.StartsWith( "TextureCube<", StringComparison.Ordinal ) => "MaterialTextureCube",
		_ => null,
	};

	/// <summary>
	/// The struct a surface names as its Varyings (<c>typealias Varyings = X;</c>, <paramref name="varyings"/>) with every
	/// field public, as a surface struct's are: the generated entries read them for their derivatives. A nested name
	/// (<c>Water.Varyings</c>) is the struct's own and already public.
	/// </summary>
	static string PublicVaryings( string text, string varyings )
	{
		if ( varyings is null || varyings.Contains( '.' ) ) return text;
		var declaration = new Regex( $@"\bstruct\s+{Regex.Escape( varyings )}\s*\{{" ).Match( text );
		if ( !declaration.Success ) return text;
		var open = declaration.Index + declaration.Length - 1;
		var close = MatchingBrace( text, open );
		return string.Concat( text.AsSpan( 0, open + 1 ), PublicMembers( text.Substring( open + 1, close - open - 1 ) ), text.AsSpan( close ) );
	}

	/// <summary>A struct body with each declaration at its own depth made public (interpolation modifiers and semantics kept).</summary>
	static string PublicMembers( string body )
	{
		var lines = body.Split( '\n' );
		var bare = ShaderDeclaration.Masked( body ).Bare.Split( '\n' );
		var depth = 0;
		for ( int i = 0; i < lines.Length; i++ )
		{
			var trimmed = bare[i].Trim();
			if ( depth == 0 && trimmed.EndsWith( ';' ) && !trimmed.StartsWith( "public ", StringComparison.Ordinal ) && !trimmed.StartsWith( "static ", StringComparison.Ordinal ) && !trimmed.StartsWith( "typealias ", StringComparison.Ordinal ) )
			{
				var lead = lines[i].Length - lines[i].TrimStart().Length;
				lines[i] = lines[i][..lead] + "public " + lines[i][lead..];
			}

			foreach ( var c in bare[i] )
			{
				if ( c == '{' ) depth++;
				else if ( c == '}' ) depth--;
			}
		}

		return string.Join( '\n', lines );
	}

	/// <summary>
	/// The members of the struct a surface names as its Varyings that read the mesh (a field with a semantic: <c>float4 Blend :
	/// TEXCOORD4;</c>), as (type, name, semantic); empty for none, or for a nested name.
	/// </summary>
	internal static List<(string Type, string Name, string Semantic)> MeshVaryings( string text, string varyings )
	{
		var found = new List<(string, string, string)>();
		if ( varyings is null || varyings.Contains( '.' ) ) return found;
		var bare = ShaderDeclaration.Masked( text ).Bare;
		var declaration = new Regex( $@"\bstruct\s+{Regex.Escape( varyings )}\s*\{{" ).Match( bare );
		if ( !declaration.Success ) return found;
		var open = declaration.Index + declaration.Length - 1;
		var close = MatchingBrace( bare, open );
		foreach ( Match m in MeshField().Matches( bare.Substring( open + 1, close - open - 1 ) ) ) found.Add( (m.Groups["type"].Value, m.Groups["name"].Value, m.Groups["semantic"].Value) );
		return found;
	}

	[GeneratedRegex( @"(?:^|[;{}])\s*(?:(?:public|nointerpolation|linear|centroid|noperspective)\s+)*(?<type>[A-Za-z_]\w*)\s+(?<name>[A-Za-z_]\w*)\s*:\s*(?<semantic>[A-Za-z_]\w*)\s*;", RegexOptions.Multiline )]
	private static partial Regex MeshField();

	static int MatchingBrace( string text, int open )
	{
		var depth = 0;
		for ( int i = open; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				i = text.IndexOf( '\n', i );
				if ( i < 0 ) break;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				i = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				if ( i < 0 ) break;
				i++;
				continue;
			}

			if ( c == '{' ) depth++;
			else if ( c == '}' && --depth == 0 ) return i;
		}

		throw new ShaderCompileException( null, "A struct has no closing brace" );
	}
}

/// <summary>
/// A surface or <c>[Material]</c> struct's fields from Slang's reflection (their types, and a scalar's initializer)
/// and its declaration (their attributes, and the initializers the compiler evaluates, <see cref="ShaderDeclaration"/>), laid
/// out as a record; and the hooks its type declares.
/// </summary>
internal static unsafe class MaterialReflection
{
	public static MaterialLayout Read( SlangRequest request, MaterialDeclaration declaration, string path )
	{
		var type = declaration.Name;
		var structType = Struct( request, type, path );
		var fields = new List<MaterialField>();
		var count = SlangApi.TypeGetFieldCount( structType );
		for ( uint i = 0; i < count; i++ )
		{
			var field = SlangApi.TypeGetFieldByIndex( structType, i );
			var fieldName = SlangApi.String( SlangApi.VariableGetName( field ) );
			if ( fieldName == "Varyings" ) continue;
			if ( !declaration.Layers.TryGetValue( fieldName, out var layer ) )
			{
				Add( field, fieldName, null );
				continue;
			}

			// A layer struct's instance: each member a field of its own, in the record where the instance's members are
			var layerType = SlangApi.VariableGetType( field );
			var memberCount = SlangApi.TypeGetFieldCount( layerType );
			for ( uint j = 0; j < memberCount; j++ )
			{
				var member = SlangApi.TypeGetFieldByIndex( layerType, j );
				var memberName = SlangApi.String( SlangApi.VariableGetName( member ) );
				var made = layer.Members.FirstOrDefault( m => m.Member == memberName ) ?? throw new ShaderCompileException( path, $"{type}.{fieldName}: {layer.Struct}.{memberName} isn't a member the declaration read" );
				Add( member, made.Name, $"{fieldName}.{memberName}" );
			}
		}

		void Add( IntPtr field, string fieldName, string access )
		{
			var fieldType = SlangApi.VariableGetType( field );
			var (kind, components) = Classify( fieldType ) ?? throw new ShaderCompileException( path, $"{path}({declaration.Line}): error: {type}.{fieldName}: a material field is a bool, int, uint or float, a vector of up to four of them, a Texture2D or a TextureCube; not {SlangApi.String( SlangApi.TypeGetName( fieldType ) ) ?? "this type"}" );

			string group = null;
			float? min = null, max = null;
			float[] value = null;
			var srgb = false;
			var opacity = false;
			var specialize = false;
			string source = null;
			SurfaceStateRule[] renderStates = null;
			var all = declaration.FieldAttributes.TryGetValue( fieldName, out var declared ) ? declared : [];
			foreach ( var attribute in all )
			{
				switch ( attribute.Name )
				{
					case "Group":
						group = attribute[0];
						break;
					case "Range":
						min = Number( attribute[0] );
						max = Number( attribute[1] );
						break;
					case "Default":
						value = attribute.Arguments.Select( a => Number( a ) ?? 0 ).ToArray();
						break;
					case "Srgb":
						srgb = attribute[0] != "false";
						break;
					case "Opacity":
						opacity = true;
						break;
					case "Specialize":
						specialize = true;
						break;
					case "Source" or "Feature":
						source = attribute[0];
						break;
					case "RenderState":
						try
						{
							renderStates = [.. renderStates ?? [], .. SurfaceStateRule.Parse( attribute[0] ?? "" )];
						}
						catch ( FormatException e )
						{
							throw new ShaderCompileException( path, $"{type}.{fieldName}: [RenderState]: {e.Message}" );
						}

						break;
				}
			}

			// A field's default is its initializer: a scalar's as Slang's reflection gives it, else as the declaration
			// evaluated it (Slang reflects no vector's)
			if ( components == 1 && kind is not (MaterialFieldKind.Texture2D or MaterialFieldKind.TextureCube) && SlangApi.VariableHasDefaultValue( field ) != 0 )
			{
				float f;
				long l;
				if ( kind == MaterialFieldKind.Float && SlangApi.VariableGetDefaultValueFloat( field, &f ) >= 0 ) value = [f];
				else if ( kind != MaterialFieldKind.Float && SlangApi.VariableGetDefaultValueInt( field, &l ) >= 0 ) value = [kind == MaterialFieldKind.Bool ? (l != 0 ? 1 : 0) : l];
			}

			if ( value is null && declaration.FieldInitializers.TryGetValue( fieldName, out var initializer ) )
				throw new ShaderCompileException( path, $"{path}({declaration.Line}): error: {SurfaceVocabulary.NotConstant( $"{type}.{fieldName}", SlangApi.String( SlangApi.TypeGetName( fieldType ) ) ?? "the field's type", initializer )}" );

			if ( renderStates is not null && (kind is MaterialFieldKind.Texture2D or MaterialFieldKind.TextureCube || components != 1) )
				throw new ShaderCompileException( path, $"{type}.{fieldName}: a render state field is a bool, int, uint or float" );
			if ( opacity && kind != MaterialFieldKind.Texture2D )
				throw new ShaderCompileException( path, $"{type}.{fieldName}: [Opacity] is for a Texture2D field" );
			fields.Add( new MaterialField( fieldName, kind, components, 0, value, group, min, max, srgb ) { Opacity = opacity, Source = source, RenderStates = renderStates, Specialize = specialize, Attributes = all, Access = access } );
		}

		// A pipeline is specialised for at most MaxFeatures: one past them would stay unspecialised without a word
		if ( fields.Where( f => f.IsFeature ).Skip( MaterialLayout.MaxFeatures ).FirstOrDefault() is { } extra )
			throw new ShaderCompileException( path, $"{type}.{extra.Name}: [Specialize] on more than {MaterialLayout.MaxFeatures} fields; a pipeline is specialised for at most {MaterialLayout.MaxFeatures}" );

		return MaterialLayout.Create( type, fields, RenderState( declaration.Attributes, type, path ), declaration.Attributes );
	}

	static IntPtr Struct( SlangRequest request, string type, string path )
	{
		var name = Encoding.UTF8.GetBytes( type + "\0" );
		IntPtr structType;
		fixed ( byte* n = name ) structType = SlangApi.FindTypeByName( request.Reflection, n );
		if ( structType == IntPtr.Zero || SlangApi.TypeGetKind( structType ) != SlangApi.TypeKindStruct )
			throw new ShaderCompileException( path, $"The struct {type} isn't a struct Slang can reflect" );
		return structType;
	}

	/// <summary>The hooks the struct <paramref name="type"/> declares (<see cref="SurfaceSyntax.HookNames"/>), found on its type by name.</summary>
	public static SurfaceHooks Hooks( SlangRequest request, string type, string path )
	{
		var structType = Struct( request, type, path );
		var hooks = SurfaceHooks.None;
		foreach ( var hook in SurfaceSyntax.HookNames )
		{
			var name = Encoding.UTF8.GetBytes( hook + "\0" );
			IntPtr function;
			fixed ( byte* n = name ) function = SlangApi.FindFunctionByNameInType( request.Reflection, structType, n );
			if ( function == IntPtr.Zero ) continue;
			hooks |= hook switch
			{
				"Displace" => SurfaceHooks.Displace,
				"Vertex" => SurfaceHooks.Vertex,
				"BuildVertex" => SurfaceHooks.VertexStage,
				"Light" => SurfaceHooks.Light,
				"SunLight" => SurfaceHooks.SunLight,
				"Composite" => SurfaceHooks.Composite,
				"ShadowOpacity" => SurfaceHooks.ShadowOpacity,
				"ShadeLayers" => SurfaceHooks.ShadeLayers,
				_ => SurfaceHooks.Shade,
			};
		}

		return hooks;
	}

	/// <summary>The struct's render-state attributes (<c>[Blend( BlendMode.Alpha )]</c>, <c>[NoDepthWrite]</c>, ...) as defaults.</summary>
	static SurfaceRenderDefaults RenderState( IReadOnlyList<SurfaceAttribute> attributes, string type, string path )
	{
		var state = SurfaceRenderDefaults.None;
		foreach ( var attribute in attributes )
		{
			switch ( attribute.Name )
			{
				case "Blend":
					try
					{
						state = state with { Blend = SurfaceStateRule.ParseBlend( attribute[0] ?? "" ) };
					}
					catch ( FormatException e )
					{
						throw new ShaderCompileException( path, $"{type}: [Blend]: {e.Message}" );
					}

					break;
				case "DepthWrite": state = state with { DepthWrite = true }; break;
				case "NoDepthWrite": state = state with { DepthWrite = false }; break;
				case "NoDepthTest": state = state with { DepthTest = false }; break;
				case "DepthBias": state = state with { DepthBias = Number( attribute[0] ) ?? 0, SlopeDepthBias = Number( attribute[1] ) ?? 0 }; break;
				case "TwoSided": state = state with { TwoSided = true }; break;
				case "AlphaTest": state = state with { AlphaTest = true }; break;
				case "Translucent": state = state with { Translucent = true }; break;
			}
		}

		return state;
	}

	/// <summary>
	/// The float scalar and vector fields of the struct <paramref name="type"/> (a surface's Varyings), whose derivatives the
	/// passes take.
	/// </summary>
	public static List<string> FloatFields( SlangRequest request, string type, string path )
	{
		var reflection = request.Reflection;
		var name = Encoding.UTF8.GetBytes( type + "\0" );
		IntPtr structType;
		fixed ( byte* n = name ) structType = SlangApi.FindTypeByName( reflection, n );
		if ( structType == IntPtr.Zero || SlangApi.TypeGetKind( structType ) != SlangApi.TypeKindStruct )
			throw new ShaderCompileException( path, $"The Varyings {type} isn't a struct Slang can reflect: name it with typealias Varyings = YourStruct;" );

		var fields = new List<string>();
		var count = SlangApi.TypeGetFieldCount( structType );
		for ( uint i = 0; i < count; i++ )
		{
			var field = SlangApi.TypeGetFieldByIndex( structType, i );
			if ( Classify( SlangApi.VariableGetType( field ) ) is (MaterialFieldKind.Float, _ ) ) fields.Add( SlangApi.String( SlangApi.VariableGetName( field ) ) );
		}

		return fields;
	}

	static (MaterialFieldKind Kind, int Components)? Classify( IntPtr type )
	{
		switch ( SlangApi.TypeGetKind( type ) )
		{
			case SlangApi.TypeKindScalar:
				return Scalar( SlangApi.TypeGetScalarType( type ) ) is { } s ? (s, 1) : null;
			case SlangApi.TypeKindVector:
				var count = (int)SlangApi.TypeGetElementCount( type );
				return count <= 4 && Scalar( SlangApi.TypeGetScalarType( SlangApi.TypeGetElementType( type ) ) ) is { } v ? (v, count) : null;
			case SlangApi.TypeKindStruct:
				return SlangApi.String( SlangApi.TypeGetName( type ) ) switch
				{
					"MaterialTexture2D" => (MaterialFieldKind.Texture2D, 1),
					"MaterialTextureCube" => (MaterialFieldKind.TextureCube, 1),
					_ => null,
				};
			default:
				return null;
		}
	}

	static MaterialFieldKind? Scalar( int scalar ) => scalar switch
	{
		SlangApi.ScalarFloat32 => MaterialFieldKind.Float,
		SlangApi.ScalarInt32 => MaterialFieldKind.Int,
		SlangApi.ScalarUInt32 => MaterialFieldKind.UInt,
		SlangApi.ScalarBool => MaterialFieldKind.Bool,
		_ => null,
	};

	static float? Number( string text ) => text is not null && float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) ? f : null;
}
