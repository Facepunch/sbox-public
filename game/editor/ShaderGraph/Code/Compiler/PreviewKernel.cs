using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Editor.ShaderGraph;

/// <summary>
/// One surface for live editing. A graph supplies a list of operations in dependency order.
/// Use the node catalog's Slang implementations so tools and saved materials agree.
/// </summary>
[Sandbox.SkipHotload]
internal sealed class PreviewKernel
{
	internal const int Capacity = 512;
	internal const string Attribute = "sg_program";
	internal readonly GraphShader Shader;
	internal readonly Dictionary<string, int> Operations = new();

	// Each instruction has an operation, a result width and up to six source registers.
	// Register zero is always zero. A scalar broadcasts, shorter vectors pad with zeros.
	internal PreviewKernel( bool post, NodeDefinition[] nodes )
	{
		var header = new StringBuilder();
		var includes = new StringBuilder();
		var imports = new HashSet<string>();
		if ( !post ) Include( "sbox.surface" );
		Include( "sbox.material" );
		if ( !post ) Include( "sbox/view_environment.slangh" );
		var functions = new StringBuilder();
		var sceneFunctions = post ? new StringBuilder() : null;
		var cases = new StringBuilder();

		var vertexCases = new StringBuilder();
		void Add( string key, string expression, string vertex = null )
		{
			int id = Operations.Count + 1;
			Operations.Add( key, id );
			string Case( string value ) => $"                case {id}: result = {value}; break;";
			cases.AppendLine( Case( expression ) );
			if ( vertex != "" ) vertexCases.AppendLine( Case( vertex ?? expression ) );
		}

		void Include( string module )
		{
			if ( module == null || !imports.Add( module ) ) return;
			if ( module.EndsWith( ".slangh", StringComparison.Ordinal ) ) includes.AppendLine( $"#include \"{module}\"" );
			else header.AppendLine( $"import {module};" );
		}

		Add( "UV0", "float4( i.Uv, 0, 0 )" );
		Add( "Time", SurfaceCompiler.ClockAttribute );
		Add( "SwizzleVector", "float4( a[int( b.x )], a[int( c.x )], a[int( r[extra.x].x )], a[int( r[extra.y].x )] )" );
		// Read simple inputs from the same node definitions used by the saved shader.
		var domain = post ? NodeDomain.PostProcess : NodeDomain.OpaqueOrMasked;
		var inputsCompiler = SurfaceCompiler.ForInputs( domain );
		foreach ( var node in nodes )
		{
			if ( !node.IsContextInput || !node.Supports( domain ) ) continue;
			foreach ( var port in node.Outputs )
			{
				var value = node.Emit( inputsCompiler, null, port ).As( 4 );
				Add( node.Name + port, value, node.RequiresPixel( port ) ? "" : value );
			}
		}
		if ( !post )
		{
			Add( "ProjectionPosition", "float4( i.Position / 39.3701, 0 )" );
			Add( "ProjectionNormal", "float4( normalize( i.Normal ), 0 )" );
			Add( "TangentViewVector", "float4( mul( float3x3( a.xyz, b.xyz, normalize( c.xyz ) ), r[extra.x].xyz ), 0 )" );
			Add( "Incident", "float4( normalize( a.xyz - i.Camera ), 0 )" );
			Add( "NegativeView", "float4( -i.View, 0 )", "float4( -normalize( i.Camera - i.Position ), 0 )" );
			Add( "Tint", "i.VertexTint", "" );
			Add( "UV2", "float4( i.Varyings.UV2, 0, 0 )", "float4( v.UV2, 0, 0 )" );
			Add( "UV3", "float4( i.Varyings.UV3, 0, 0 )", "float4( v.UV3, 0, 0 )" );
			Add( "VertexColor", "i.Varyings.Color", "v.Color" );
			Add( "VertexAlpha", "i.Varyings.Color.a", "v.Color.a" );
			Add( "VertexPaintColor", "i.Varyings.PaintTint", "v.PaintTint" );
			Add( "VertexPaintBlend", "i.Varyings.PaintBlend", "v.PaintBlend" );
			Add( "ObjectSpaceNormal", "float4( i.Varyings.ObjectNormal, 0 )", "float4( i.ObjectNormal, 0 )" );
			Add( "ObjectPosition", "float4( i.Varyings.ObjectPosition, 0 )", "float4( i.ObjectPosition, 0 )" );
			Add( "ViewDirection", "float4( i.View, 0 )", "float4( normalize( i.Camera - i.Position ), 0 )" );
			Add( "WorldPosition", "float4( i.Position, 0 )" );
			Add( "WorldNormal", "float4( i.Normal, 0 )" );
			Add( "IsFrontFace", "i.FrontFace ? 1.0 : 0.0", "" );
			Add( "DefaultNormal", "float4( a.x != 0 ? i.Normal : float3( 0, 0, 1 ), 0 )", "" );
			Add( "TransformNormal", "float4( previewNormal( i, a.xyz, b.x != 0, uint( c.x ), r[extra.x].x != 0 ), 0 )", "" );
		}
		else
		{
			Add( "g_tPostSceneColor", "readImage( g_tPostSceneColor, a.xy, 0, r[extra.x] )" );
			Add( "WorldPosition", "float4( i.WorldPosition( i.Uv ), 0 )" );
			Add( "ViewDirection", $"float4( {SurfaceCompiler.PostViewDirection}, 0 )" );
		}

		var pixel = post ? "i.Position" : "i.ScreenPosition";
		var size = post ? "g_vViewportSize" : "i.ViewportSize";
		var uv = post ? "i.Uv" : "((i.ScreenPosition.xy - i.ViewportOffset) / i.ViewportSize)";
		functions.AppendLine( SurfaceCompiler.SceneSizeFunction );
		Add( "SceneSize", SurfaceCompiler.SceneSize( post ), "" );
		Add( "SceneUV", post ? "float4( i.Uv, 0, 0 )" : "float4( i.ScreenUv, 0, 0 )", "" );
		var addressed = "float2( addressUV( a.x, uint( b.x ) ), addressUV( a.y, uint( c.x ) ) )";
		Add( "SceneColor", post ? $"g_tPostSceneColor.Sample( g_sAniso, {addressed} )" :
			$"sg_frameBuffer.Sample( g_sAniso, {addressed} * i.FrameBufferUvScale )", "" );
		Add( "Depth", post ? "previewDepth( a.xy, uint( b.x ) )" : "previewDepth( i, sg_depth, a.xy, uint( b.x ) )", "" );
		Add( "LinearDepth", post ? "previewDepth( a.xy, 1 )" : "previewDepth( i, sg_depth, a.xy, 1 )", "" );
		Add( "ScreenPosition", pixel, "" );
		Add( "ScreenRaw", $"float4( {uv}, {pixel}.z, 1 ) / {pixel}.w", "" );
		Add( "ScreenCoordinate", $"float4( screenUV( {uv}, {pixel}.xy, {size}, uint( a.x ) ), 0, 0 )", "" );

		const string scale = "(dot( a.xy, a.xy ) <= 1e-8 ? float2( 1 ) : a.xy)";
		string Coordinates( string fields ) => post ? "(b.x == 0 ? i.Uv : float2( 0 ))"
			: $"(b.x == 2 ? {fields}.UV3 : b.x == 1 ? {fields}.UV2 : i.Uv)";
		Add( "TextureCoord", $"float4( {Coordinates( "i.Varyings" )} * {scale}, 0, 0 )", $"float4( {Coordinates( "v" )} * {scale}, 0, 0 )" );
		Add( "TileAndOffset", "r[extra.x].x != 0 ? frac( a * b + c ) : a * b + c" );
		Add( "RemapValue", "remap( a, b, c, r[extra.x], r[extra.y], r[extra.z].x != 0 )" );
		Add( "Select", "c.x != 0 ? a : b" );
		Add( "Compare", "compareValue( a.x, b.x, uint( c.x ) ) ? 1.0 : 0.0" );
		Add( "Fresnel", "pow( 1.0 - dot( normalize( a.xyz ), b.xyz ), c.x )" );
		Add( "FresnelDirection", "pow( 1.0 - dot( normalize( a.xyz ), normalize( b.xyz ) ), c.x )" );
		functions.AppendLine( SurfaceCompiler.BlendFunctions[3].Source );
		Add( "Blend", "blendColor( a, b, c, r[extra.x].x != 0, int( r[extra.y].x ) )" );
		Add( "Append1", "float4( a.x, b.xyz )" );
		Add( "Append2", "float4( a.xy, b.xy )" );
		Add( "Append3", "float4( a.xyz, b.x )" );
		Add( "OneMinus", "1.0 - a" );
		Add( "Component", "a[extra.x]" );
		Add( "CombineVector", "float4( a.x, b.x, c.x, r[extra.x].x )" );
		// A texture's bindless index is a live input like a numeric value. All the
		// graph's images can use the same instructions, regardless of their names.
		Add( "TextureSampler", "readImage( BindlessTexture2D( uint( c.x ) ).Get(), a.xy, b.x, r[extra.x] )",
			"readVertexImage( BindlessTexture2D( uint( c.x ) ).Get(), a.xy, b.x, r[extra.x] )" );
		functions.AppendLine( SurfaceCompiler.PreviewRamp );
		Add( "ColorRamp", "sg_ramp( BindlessTexture2D( uint( b.x ) ).Get(), a.x )" );

		string[] arguments = ["a", "b", "c", "r[extra.x]", "r[extra.y]", "r[extra.z]"];
		foreach ( var node in nodes.Where( n => n.Supports( domain ) ).OrderBy( n => n.Name, StringComparer.Ordinal ) )
		{
			if ( !post && node.ReadsSceneColor ) continue;
			if ( node.UnaryOperations is {} operations )
			{
				string call = $"{operations[0]}( a )";
				for ( int i = 1; i < operations.Length; ++i )
					call = $"b.x == {i} ? {operations[i]}( a ) : {call}";
				Add( node.Name, call, node.UsesScreenDerivatives ? "" : call );
				continue;
			}
			if ( post && node.Operation is ShaderFunction { Module: not null } or ShaderIntrinsic { Module: not null } ) continue;
			switch ( node.Operation )
			{
				case ShaderFunction fn:
					var count = fn.Inputs.Length + (fn.Toggle == null ? 0 : 1) + (fn.Choice == null ? 0 : 1);
					if ( count > arguments.Length ) continue;
					Include( fn.Module );
					(node.ReadsSceneColor ? sceneFunctions : functions).AppendLine( fn.Declaration( node.Name ) );
					var inputs = fn.Inputs.Select( (input, i) => new SurfaceCompiler.Value( arguments[i], 4 ).As( input.Width ) ).ToList();
					if ( fn.Toggle != null ) inputs.Add( $"{arguments[inputs.Count]}.x != 0" );
					if ( fn.Choice != null ) inputs.Add( $"int( {arguments[inputs.Count]}.x )" );
					var call = $"sg_{node.Name}( {string.Join( ", ", inputs )} )";
					Add( node.Name, new SurfaceCompiler.Value( call, fn.Width ).As( 4 ), node.UsesScreenDerivatives ? "" : null );
					break;

				case ShaderIntrinsic op:
					Include( op.Module );
					// Reductions and normalization depend on the number of active lanes.
					if ( op.ScalarResult || op.Operation == "normalize" )
					{
						for ( int width = 1; width <= 4; width++ )
							Add( node.Name + width, Intrinsic( op, width ) );
					}
					else Add( node.Name, Intrinsic( op, op.OperandWidth == 0 ? 4 : op.OperandWidth ) );
					break;
			}
		}

		// The common result write broadcasts scalars and clears unused vector lanes.
		Add( "Cast", "a" );
		Add( "CastBool", "float4( a.x != 0.0 ? 1.0 : 0.0 )" );
		Add( "CastInt", "trunc( a )" );

		var common = $$"""
			{{header}}{{includes}}
			{{functions}}

			float addressUV( float x, uint mode )
			{
			    if ( mode == 1 ) return 1 - abs( frac( x * 0.5 ) * 2 - 1 );
			    if ( mode == 2 ) return saturate( x );
			    if ( mode == 3 ) return x < 0 || x > 1 ? 0.5 : x;
			    if ( mode == 4 && abs( x ) < 2 ) return 1 - abs( abs( x ) - 1 );
			    return x;
			}

			float4 processColor( float4 color, float processor )
			{
			    return processor == {{SurfaceCompiler.InverseProcessor}} ? 1.0 - color : color;
			}

			// Match Sampler.Coordinates when a single hardware address mode cannot express both axes.
			float textureAxis( float x, uint mode )
			{
			    {{SurfaceCompiler.PreviewTextureAxes}}
			    return x;
			}

			float2 textureUV( float2 uv, float4 settings )
			{
			    if ( settings.w == 0 ) return uv;
			    return float2( textureAxis( uv.x, uint( settings.y ) ), textureAxis( uv.y, uint( settings.z ) ) );
			}

			float4 readImage( Texture2D image, float2 uv, float processor, float4 settings )
			{
			    float4 color = image.Sample( BindlessSampler( uint( settings.x ) ), textureUV( uv, settings ) );
			    return processColor( color, processor );
			}

			float4 remap( float4 value, float4 lo, float4 hi, float4 start, float4 end, bool limit )
			{
			    float4 fraction = (value - lo) / (hi - lo);
			    float4 t = limit ? select( hi == lo, select( value > lo, 1.0, 0.0 ), saturate( fraction ) ) :
			        select( hi == lo, 0.0, fraction );
			    return lerp( start, end, t );
			}

			bool compareValue( float a, float b, uint op )
			{
			    return op == 0 ? a == b : op == 1 ? a != b : op == 2 ? a > b :
			        op == 3 ? a < b : op == 4 ? a >= b : a <= b;
			}

			float4 blendColor( float4 a, float4 b, float4 t, bool limit, int mode )
			{
			    float4 mixed = lerp( a, sg_blend4( a, b, mode ), t );
			    return limit ? saturate( mixed ) : mixed;
			}

			float2 screenUV( float2 uv, float2 pixel, float2 size, uint mode )
			{
			    float2 center = uv * 2 - 1;
			    return mode == 3 ? pixel : mode == 2 ? frac( center * float2( size.x / size.y, 1 ) ) : mode == 1 ? center : uv;
			}
			""";

		Add( "TextureCube", "processColor( BindlessTextureCube( uint( c.x ) ).Sample( BindlessSampler( uint( r[extra.x].x ) ), a.xyz ), b.x )",
			"processColor( BindlessTextureCube( uint( c.x ) ).SampleLevel( BindlessSampler( uint( r[extra.x].x ) ), a.xyz, 0 ), b.x )" );
		if ( !post )
		{
			const string projected = "( BindlessTexture2D( uint( r[extra.x].x ) ).Get(), a.xyz, b.xyz, c.x, r[extra.y] )";
			Add( "TextureTriplanar", "projectColor" + projected, "projectVertexColor" + projected );
			Add( "NormapMapTriplanar", "projectNormal" + projected, "projectVertexNormal" + projected );
		}

		if ( post )
		{
			// Keep reusable functions out of the pass metadata scan. Only the effect has access to scene color.
			Shader = new( common, new GraphPass( $$"""
				import sbox.post.v1;
				import sbox.material;
				import "graph.slang";

				{{sceneFunctions}}
				float previewDepth( float2 pixel, uint mode )
				{
				    float raw = Depth::Get( pixel );
				    float eye = Depth::Linearize( Depth::Normalize( raw ), pixel - g_vViewportOffset );
				    return mode == 0 ? raw : mode == 1 ? eye : saturate( eye / g_flFarPlane );
				}

				public struct GraphEffect : IPostProcess
				{
				    [Attribute( "{{Attribute}}" )] Texture2D program;
				    [Attribute( "{{SurfaceCompiler.ClockAttribute}}" )] float {{SurfaceCompiler.ClockAttribute}};
				    [Attribute( "{{SurfaceCompiler.ChannelAttribute}}" )] float channel;
				    public float4 Shade( PostInput i )
				    {
				        uint4 target = uint4( program.Load( int3( 0, 0, 0 ) ) );
				{{Evaluate( cases )}}
				        float3 color = r[target.x].xyz;
				        if ( channel > 0 ) color = channel > target.z ? 0.0 : r[target.x][uint( channel ) - 1];
				        return float4( color, r[target.y].x );
				    }
				}
				""" ) );
			return;
		}

		// Keep Evaluate separate from lighting. Inlining the entire node switch slows SPIR-V optimization.
		var source = $$"""
			{{common}}
			Texture2D program < Attribute( "{{Attribute}}" ); SrgbRead( false ); >;
			float {{SurfaceCompiler.ClockAttribute}} < Attribute( "{{SurfaceCompiler.ClockAttribute}}" ); >;
			float channel < Attribute( "{{SurfaceCompiler.ChannelAttribute}}" ); >;
			Texture2D sg_depth < Attribute( "DepthChainDownsample" ); SrgbRead( false ); >;
			Texture2D sg_frameBuffer < Attribute( "FrameBufferCopyTexture" ); SrgbRead( false ); >;
			{{SurfaceCompiler.ProjectionFunction( false )}}
			{{SurfaceCompiler.ProjectionFunction( true )}}
			{{SurfaceCompiler.ProjectionFunction( false, vertex: true )}}
			{{SurfaceCompiler.ProjectionFunction( true, vertex: true )}}
			float4 readVertexImage( Texture2D image, float2 uv, float processor, float4 settings )
			{
			    float4 color = image.SampleLevel( BindlessSampler( uint( settings.x ) ), textureUV( uv, settings ), 0 );
			    return processColor( color, processor );
			}

			struct PreviewVaryings
			{
			    float4 Color : COLOR0;
			    float2 UV2 : TEXCOORD1;
			    float2 UV3 : TEXCOORD2;
			    float4 PaintBlend : TEXCOORD4;
			    float4 PaintTint : TEXCOORD5;
			    float3 ObjectNormal;
			    float3 ObjectPosition;
			    float4 ObjectTangent;
			}

			float previewDepth( SurfaceInput<PreviewVaryings> i, Texture2D depth, float2 pixel, uint mode )
			{
			    float raw = depth.Load( int3( pixel, 0 ) ).r;
			    float2 xy = ((pixel - i.ViewportOffset) / i.ViewportSize) * float2( 2, -2 ) + float2( -1, 1 );
			    float z = saturate( (raw - i.DepthRange.x) / max( i.DepthRange.y - i.DepthRange.x, 1e-6 ) );
			    float4 view = mul( i.ProjectionToView, float4( xy, z, 1 ) );
			    float eye = -view.z / view.w;
			    return mode == 0 ? raw : mode == 1 ? eye : saturate( eye / i.FarPlane );
			}

			float3 previewNormal( SurfaceInput<PreviewVaryings> i, float3 n, bool decode, uint source, bool world )
			{
			    if ( decode ) n = DecodeNormal( n );
			    float3 normal = i.Varyings.ObjectNormal;
			    float4 tangent = i.Varyings.ObjectTangent;
			    if ( source == 1 ) n = mul( float3x3( tangent.xyz, cross( normal, tangent.xyz ) * tangent.w, normal ), n );
			    if ( source == 2 ) n = mul( float3x3( i.TangentU, i.TangentV, i.Normal ), n );
			    return world ? TransformNormal( n, i.Normal, i.TangentU, i.TangentV ) : n;
			}

			struct GraphSurface
			{
			    typealias Varyings = PreviewVaryings;

			    void Vertex( inout WorldVertexInput i, inout Varyings v )
			    {
			        v.ObjectNormal = i.ObjectNormal;
			        v.ObjectPosition = i.ObjectPosition;
			        v.ObjectTangent = i.ObjectTangent;
			        uint4 target = uint4( program.Load( int3( 0, 1, 0 ) ) );
			        if ( target.w == 0 ) return;
			{{Evaluate( vertexCases, true )}}
			        i.Position += r[target.x].xyz;
			    }

			    [noinline] void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
			    {
			        uint4 target = uint4( program.Load( int3( 0, 0, 0 ) ) );
			        uint4 lighting = uint4( program.Load( int3( 1, 0, 0 ) ) );
			{{Evaluate( cases )}}
			        o.Albedo = r[target.x].xyz;
			        o.Opacity = saturate( r[target.y].x );
			        o.AlphaTestReference = program.Load( int3( 0, 1, 0 ) ).z;
			        if ( lighting.w == 0 )
			        {
			            o.Unlit = true;
			            o.Fog = false;
			            if ( channel > 0 ) o.Albedo = channel > target.z ? 0.0 : r[target.x][uint( channel ) - 1];
			            return;
			        }
			        o.Emission = r[target.z].xyz;
			        o.Roughness = saturate( r[lighting.x].x );
			        o.Metalness = saturate( r[lighting.y].x );
			        o.AmbientOcclusion = saturate( r[lighting.z].x );
			        if ( lighting.w > 1 ) o.Normal = TransformNormal( r[lighting.w - 1].xyz, i.Normal, i.TangentU, i.TangentV );

			        uint4 advanced = uint4( program.Load( int3( 1, 1, 0 ) ) );
			        if ( advanced.x != 0 )
			        {
			            o.Transmission = saturate( r[advanced.x - 1].xyz );
			            o.BackfaceTransmission = true;
			        }
			        if ( advanced.y != 0 )
			        {
			            o.UseBentNormals = true;
			            o.BentNormal = TransformNormal( r[advanced.y - 1].xyz, i.Normal, i.TangentU, i.TangentV );
			            o.BentDiffuseNormal = o.BentNormal;
			        }
			        if ( advanced.z != 0 )
			        {
			            o.TwoLobeSpecularRatio = saturate( r[advanced.z - 1].x );
			            o.SecondLobeRoughness = max( r[advanced.w - 1].x, 0.0 );
			        }
			    }
			}

			// Preserve opacity for blending. The pixel entry applies cutouts only for masked draws.
			#define S_TRANSLUCENT 1
			#define S_ALPHA_TEST 0
			#define S_TRANSMISSIVE 1
			#define S_TWO_LOBE_SPECULAR 1
			#define SURFACE_VERTEX_HOOK 1
			#define SURFACE_VARYINGS 1
			typealias SurfaceType = GraphSurface;
			#include "sbox/surface_passes.slangh"

			{{GraphPass.Derivatives( true, true, true )}}
			""";

		Shader = new( source, LivePass );
	}

	// The renderer needs a static combo to draw translucent previews after the sky.
	private static readonly GraphPass LivePass = new( """
		#include "sbox/pass.slangh"
		import graph;
		import sbox.surface;
		Mode( Forward );
		Mode( Depth );
		Feature( F_TRANSLUCENT, 0..1 );
		StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );
		Feature( F_ALPHA_TEST, 0..1 );
		Feature( F_RENDER_BACKFACES, 0..1 );
		[Material] public struct GraphPreview {}

		BoolAttribute( ScreenDerivatives, true );
		BoolAttribute( AnimatesVertices, true );
		BoolAttribute( Translucent, F_TRANSLUCENT );
		BoolAttribute( AlphaTest, F_ALPHA_TEST );
		BoolAttribute( NeedsLightProbe, true );
		RenderState( AlphaToCoverageEnable, F_ALPHA_TEST );
		RenderState( CullMode, F_RENDER_BACKFACES ? NONE : BACK );
		RenderState( BlendEnable, F_TRANSLUCENT );
		RenderState( SrcBlend, SRC_ALPHA );
		RenderState( DstBlend, INV_SRC_ALPHA );
		RenderState( DepthWriteEnable, !F_TRANSLUCENT );

		#if PROGRAM == VFX_PROGRAM_VS
		[shader( "vertex" )]
		SurfaceVertexOutput MainVs( VS_INPUT i, float4 color : COLOR0, float2 uv2 : TEXCOORD1, float2 uv3 : TEXCOORD2,
		    float4 paintBlend : TEXCOORD4, float4 paintTint : TEXCOORD5 )
		{
		    SurfaceVaryings v = {};
		    v.Color = color;
		    v.UV2 = uv2;
		    v.UV3 = uv3;
		    v.PaintBlend = paintBlend;
		    v.PaintTint = paintTint.a == 0 ? float4( 1 ) : paintTint;
		    SurfaceVertexOutput output = SurfaceVertexMain( i, v );
		    output.MaterialOffset = 0; // Preview values come from the program texture.
		    return output;
		}
		#else
		[shader( "pixel" )]
		float4 MainPs( SurfaceVertexOutput i, bool front : SV_IsFrontFace ) : SV_Target0
		{
		    s_SurfaceFrontFace = front;
		    SurfaceType surface = {};
		    SurfacePixelInput input = SurfaceInputOf( i );
		    SurfaceOutput output = SurfaceStart( input );
		    surface.Evaluate( input, output );
		    bool cutout = output.AlphaTestReference > 0;
		    if ( cutout ) output.Opacity = SurfaceAlphaTest( output, output.Opacity, input.Uv );
		    return SurfaceShadeCombiner( i.Pixel, output, 0, cutout );
		}
		#endif
		""" );

	private static string Evaluate( StringBuilder cases, bool vertex = false ) => $$"""
			        float4 r[{{Capacity}}];
			        r[0] = 0;
			        [loop] for ( uint n = 2; n <= min( target.w, {{Capacity - 1}}u ); ++n )
			        {
			            uint4 op = uint4( program.Load( int3( 0, n, 0 ) ) );
			            float4 data = program.Load( int3( 1, n, 0 ) );
			            if ( op.x == 0 ) { r[n] = data; continue; }
			            {{(vertex ? "if ( n < target.y ) continue;" : "")}}
			            uint4 extra = uint4( data );
			            float4 a = r[op.y], b = r[op.z], c = r[op.w];
			            float4 result = 0;
			            switch ( op.x )
			            {
			{{cases}}
			            }
			            if ( extra.w == 1 ) result = result.xxxx;
			            if ( extra.w == 2 ) result.zw = 0;
			            if ( extra.w == 3 ) result.w = 0;
			            r[n] = result;
			        }
			""";

	private static string Intrinsic( ShaderIntrinsic op, int width )
	{
		var inputs = "abc"[..op.Inputs.Length].Select( c => new SurfaceCompiler.Value( c.ToString(), 4 ).As( width ) );
		var expression = op.Infix ? $"a {op.Operation} b" : $"{op.Operation}( {string.Join( ", ", inputs )} )";
		return new SurfaceCompiler.Value( expression, op.ScalarResult ? 1 : width ).As( 4 );
	}
}
