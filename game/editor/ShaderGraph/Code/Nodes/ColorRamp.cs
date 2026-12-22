using Sandbox;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	internal static readonly Gradient DefaultRamp = Gradient.FromColors( Color.Black, Color.White );
	private const string InvalidRamp = "Use finite gradient stops and a supported blend mode.";

	// Edits and replay replace the whole field. Gradient's immutable stop lists can be shared safely.
	internal sealed class RampValue( Gradient gradient )
	{
		public Gradient Gradient { get; } = gradient;

		public bool Matches( Gradient other ) => Gradient.Blending == other.Blending &&
			SameFrames( Gradient.Colors, other.Colors ) && SameFrames( Gradient.Alphas, other.Alphas );

		// Both engine frame structs contain only floats. Compare their exact bits, including signed zero.
		private static bool SameFrames<T>( ImmutableList<T> first, ImmutableList<T> second ) where T : unmanaged
		{
			if ( first == second ) return true;
			if ( first == null || second == null || first.Count != second.Count ) return false;
			using var right = second.GetEnumerator();
			foreach ( var left in first )
			{
				right.MoveNext();
				if ( !SameBits( left, right.Current ) ) return false;
			}
			return true;
		}

		private static bool SameBits<T>( in T a, in T b ) where T : unmanaged
		{
			return Bytes( in a ).SequenceEqual( Bytes( in b ) );
			static ReadOnlySpan<byte> Bytes( in T value ) => MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) );
		}
	}
	private RampValue ramp;
	internal Gradient Gradient => ReadRamp().Gradient;

	internal RampValue ReadRamp() => ramp ??= ReadImportedRamp() ??
		throw GraphCompileException.At( Id, "Gradient", "The saved gradient is invalid. Reset the gradient in Properties or replace it with finite stops and a supported blend mode." );

	internal void SetRamp( RampValue value ) => (ramp, valueDirty) = (value, true);

	private static bool IsValidRamp( Gradient gradient ) =>
		Enum.IsDefined( gradient.Blending ) &&
		gradient.Colors?.TrueForAll( f => float.IsFinite( f.Time ) && float.IsFinite( f.Value.r ) &&
			float.IsFinite( f.Value.g ) && float.IsFinite( f.Value.b ) && float.IsFinite( f.Value.a ) ) != false &&
		gradient.Alphas?.TrueForAll( f => float.IsFinite( f.Time ) && float.IsFinite( f.Value ) ) != false;

	internal static void ValidateRamp( Gradient value )
	{
		if ( !IsValidRamp( value ) ) throw new ArgumentException( InvalidRamp );
	}
}

internal sealed partial class GraphHistory
{
	private sealed class RampChange( GraphDocument document, GraphNode node )
		: ValueChange( document, node )
	{
		private GraphNode.RampValue end;

		public void Update( Gradient value )
		{
			Changed = Start.Ramp?.Matches( value ) != true;
			end = Changed ? new( value ) : Start.Ramp;
		}

		protected override void Apply( GraphNode target ) => target.SetRamp( end );
	}

	internal void SetRamp( GraphDocument document, GraphNode node, Gradient value )
	{
		GraphNode.RampValue current = null;
		try { current = node.ReadRamp(); }
		catch ( GraphCompileException ) { } // A valid replacement repairs a damaged import.
		if ( current?.Matches( value ) == true ) return;

		var change = Previous<RampChange>( node ) ?? new( document, node );
		change.Update( value );
		RecordValue( change, "Gradient" );
	}
}

internal sealed partial class GraphDocument
{
	internal void SetRamp( GraphNode node, Gradient gradient )
	{
		if ( node.Kind != "ColorRamp" ) throw new ArgumentException( "Choose a Color Ramp node." );
		GraphNode.ValidateRamp( gradient );
		gradient.FixOrder();
		History.SetRamp( this, node, gradient );
	}
}

internal sealed partial class SurfaceCompiler
{
	private static readonly ShaderInput RampFactor = new( "Factor", 1, "0.5" )
		{ Description = "Sample the gradient from 0 to 1. A vector uses its first channel." };
	internal static readonly NodeDefinition ColorRamp = new( "ColorRamp", ["Factor"], ["Result"],
		(c, node, _) => c.SampleRamp( node ), Parameters: [RampFactor], ResultWidth: 4, Category: "Color", Title: "Color Ramp", Aliases: ["Gradient"] )
		{ Description = "Look up a color and alpha along a gradient. Factor runs from 0 on the left to 1 on the right." };

	// Each stop has two texels (time, RGBA). Wrap long strips across rows so texture
	// dimensions stay small. Short strips only allocate the first row.
	internal const int RampRowWidth = 2048;
	internal static readonly string PreviewRamp = $$"""
		float4 sg_texel( Texture2D stops, int index )
		{
		    return stops.Load( int3( index % {{RampRowWidth}}, index / {{RampRowWidth}}, 0 ) );
		}

		// First stop at or after t. Coincident stops have a hard edge at their shared time.
		float4 sg_track( Texture2D stops, int first, int count, float t, bool stepped )
		{
		    if ( count == 0 ) return 1.0;
		    int lo = first;
		    int hi = first + count - 1;
		    while ( lo < hi )
		    {
		        int mid = (lo + hi) / 2;
		        if ( sg_texel( stops, mid * 2 ).x < t ) lo = mid + 1;
		        else hi = mid;
		    }
		    float4 next = sg_texel( stops, lo * 2 + 1 );
		    float b = sg_texel( stops, lo * 2 ).x;
		    if ( lo == first || t >= b ) return next;
		    float4 previous = sg_texel( stops, lo * 2 - 1 );
		    if ( stepped ) return previous;
		    float a = sg_texel( stops, lo * 2 - 2 ).x;
		    return lerp( previous, next, (t - a) / (b - a) );
		}

		float4 sg_ramp( Texture2D stops, float t )
		{
		    int3 info = int3( stops.Load( int3( 0, 0, 0 ) ).xyz );
		    return sg_track( stops, 1, info.x, t, info.z != 0 )
		         * sg_track( stops, 1 + info.x, info.y, t, info.z != 0 );
		}
		""";

	private Value SampleRamp( GraphNode node )
	{
		var factor = Operand( node, RampFactor ).As( RampFactor.Width );
		var ramp = node.ReadRamp();
		if ( preview )
		{
			Declare( "helper:ramp", PreviewRamp );
			var stops = BindPreviewValue( node, "Gradient", new( ramp ) );
			return new( $"sg_ramp( {stops}, {factor} )", 4 );
		}

		// Published shaders need no texture, search or runtime blend switch.
		var g = ramp.Gradient;
		var color = g.Colors is { Count: > 0 } ? Sample( g.Colors.Count, false ) : "float4(1)";
		if ( g.Alphas is not { Count: > 0 } ) return new( color, 4 );
		return new( $"({color} * float4( 1, 1, 1, {Sample( g.Alphas.Count, true )} ))", 4 );

		(float Time, string Value) Stop( int index, bool alpha )
		{
			if ( alpha )
			{
				var stop = g.Alphas[index];
				return (stop.Time, Number( stop.Value ));
			}
			var frame = g.Colors[index];
			var c = frame.Value;
			return (frame.Time, Literal( [c.r, c.g, c.b, c.a] ));
		}

		string Sample( int count, bool alpha )
		{
			var (a, result) = Stop( 0, alpha );
			var start = Number( a );
			for ( int i = 1; i < count; i++ )
			{
				var (b, next) = Stop( i, alpha );
				var end = Number( b );
				var local = surface.Work.LocalName( localCount++ );
				body.Append( $"        {FloatType( alpha ? 1 : 4 )} {local} = " );
				// At a shared time the first stop wins. The next one applies just after it.
				if ( a == b || g.Blending == Gradient.BlendMode.Stepped )
					body.AppendLine( $"{factor} {(a == b ? ">" : ">=")} {end} ? {next} : {result};" );
				else
					body.AppendLine( $"lerp( {result}, {next}, saturate( ({factor} - {start}) / ({end} - {start}) ) );" );
				(a, start, result) = (b, end, local);
			}
			return result;
		}
	}
}

internal sealed partial class SurfacePreview
{
	// Coalesce all edits to a ramp before the next frame. Each viewport material can
	// share shader code while the scene object owns its own full-precision stops.
	private Dictionary<string, GraphNode.RampValue> pendingRamps;
	private Dictionary<string, (Texture Texture, Vector4[] Pixels)> ramps;

	// Publishing a material queues every ramp it uses, including those from functions.
	private void ReleaseUnusedRamps()
	{
		if ( ramps == null ) return;
		foreach ( var (field, data) in ramps )
		{
			if ( pendingRamps.ContainsKey( field ) ) continue;
			previewMesh.Attributes.Set( field, (Texture)null );
			data.Texture.Dispose();
			ramps.Remove( field );
		}
	}

	private void UploadRamp( string field, Gradient gradient )
	{
		int colors = gradient.Colors?.Count ?? 0;
		int alphas = gradient.Alphas?.Count ?? 0;
		int size = 2 * (1 + colors + alphas);
		ramps ??= new();
		if ( !ramps.TryGetValue( field, out var data ) || data.Pixels.Length < size )
		{
			var capacity = (int)System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( 32, size ) );
			var width = Math.Min( SurfaceCompiler.RampRowWidth, capacity );
			var texture = Texture.Create( width, capacity / width, ImageFormat.RGBA32323232F ).Finish();
			previewMesh.Attributes.Set( field, texture );
			data.Texture?.Dispose();
			ramps[field] = data = (texture, new Vector4[capacity]);
		}

		var pixels = data.Pixels;
		pixels[0] = new( colors, alphas, gradient.Blending == Gradient.BlendMode.Stepped ? 1 : 0, 0 );
		int index = 2;
		if ( colors != 0 )
		{
			foreach ( var frame in gradient.Colors )
			{
				pixels[index++].x = frame.Time;
				pixels[index++] = frame.Value;
			}
		}
		if ( alphas != 0 )
		{
			foreach ( var frame in gradient.Alphas )
			{
				pixels[index++].x = frame.Time;
				pixels[index++] = new( 1, 1, 1, frame.Value );
			}
		}
		data.Texture.Update<Vector4>( pixels );
	}
}
