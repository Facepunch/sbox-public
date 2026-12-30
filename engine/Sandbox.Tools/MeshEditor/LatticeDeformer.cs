using System;

namespace Editor.MeshEditor;

[Title( "Lattice" ), Icon( "grid_on" )]
public sealed record LatticeDeformer : MeshDeformer
{
	public enum Kernel { Linear, BSpline, CatmullRom, Bezier }
	public const int MaxDivisions = 8;

	public Vector3Int Divisions { get; set; } = new( 2 );
	public Vector3[] Offsets { get; set; }

	/// <summary>How the surrounding control points influence each vertex.</summary>
	[Property] public Kernel Interpolation { get; set; }

	public override void Fit( Vector3 size )
	{
		Offsets = Offsets == null ? new Vector3[Count( Divisions )] : Offsets.Select( p => p * (size / Size) ).ToArray();
		base.Fit( size );
	}

	public override MeshDeformer Prepare()
	{
		var d = Divisions;
		return d.x is >= 1 and <= MaxDivisions && d.y is >= 1 and <= MaxDivisions && d.z is >= 1 and <= MaxDivisions
			&& Offsets?.Length == Count( d ) && Enum.IsDefined( Interpolation ) ? this : null;
	}

	public override Vector3 Map( Vector3 point ) => point + Offset( point / Size + 0.5f );

	static int Count( Vector3Int d ) => (d.x + 1) * (d.y + 1) * (d.z + 1);

	public static Vector3 GridPoint( Vector3Int divisions, int index )
	{
		var row = index / (divisions.x + 1);
		return new Vector3( index % (divisions.x + 1), row % (divisions.y + 1), row / (divisions.y + 1) ) / new Vector3( divisions.x, divisions.y, divisions.z );
	}

	/// <summary>Refit only changed axes. Pass the original cage while adjusting the resolution.</summary>
	public void Resize( Vector3Int divisions, LatticeDeformer source = null )
	{
		divisions = divisions.ComponentMax( Vector3Int.One ).ComponentMin( new( MaxDivisions ) );
		if ( divisions == Divisions ) return;

		source ??= this;
		if ( Array.TrueForAll( source.Offsets, p => p == Vector3.Zero ) )
		{
			Divisions = divisions;
			Offsets = new Vector3[Count( divisions )];
			return;
		}

		Divisions = source.Divisions;
		Offsets = source.Offsets;
		for ( int axis = 0; axis < 3; axis++ )
			if ( divisions[axis] != Divisions[axis] )
				ResizeAxis( axis, divisions[axis] );
	}

	// Rows along any one axis have a fixed stride in the packed X, Y, Z grid.
	void ResizeAxis( int axis, int divisions )
	{
		var size = Divisions;
		var old = size[axis];
		size[axis] = divisions;
		var stride = axis == 0 ? 1 : axis == 1 ? size.x + 1 : (size.x + 1) * (size.y + 1);
		var result = new Vector3[Count( size )];
		Span<Vector3> input = stackalloc Vector3[old + 1];
		Span<Vector3> output = stackalloc Vector3[divisions + 1];

		for ( int line = 0; line < result.Length / output.Length; line++ )
		{
			int block = line / stride * stride;
			int lane = line % stride;
			for ( int i = 0; i < input.Length; i++ )
				input[i] = Offsets[block * input.Length + lane + i * stride];

			ResampleRow( input, output );

			for ( int i = 0; i < output.Length; i++ )
				result[block * output.Length + lane + i * stride] = output[i];
		}

		Divisions = size;
		Offsets = result;
	}

	void ResampleRow( ReadOnlySpan<Vector3> input, Span<Vector3> output )
	{
		if ( Interpolation == Kernel.Bezier && output.Length > input.Length )
		{
			// Degree elevation preserves the entire curve, including between control points.
			input.CopyTo( output );
			for ( int degree = input.Length; degree < output.Length; degree++ )
			{
				output[degree] = output[degree - 1];
				for ( int i = degree - 1; i > 0; i-- )
					output[i] = Vector3.Lerp( output[i], output[i - 1], (float)i / degree );
			}
			return;
		}

		Span<float> weights = stackalloc float[input.Length];
		for ( int i = 0; i < output.Length; i++ )
		{
			var (first, last) = Weights( Interpolation, input.Length - 1, (float)i / (output.Length - 1), weights );
			output[i] = Vector3.Zero;
			for ( int j = first; j <= last; j++ )
				output[i] += input[j] * weights[j];
		}

		if ( Interpolation == Kernel.BSpline )
			FitSpline( output );
	}

	// At each knot the cubic B-spline blends adjacent controls with weights (1, 4, 1)/6.
	// Solve that tridiagonal system for the controls. Clamped ends repeat the end control.
	static void FitSpline( Span<Vector3> row )
	{
		Span<float> upper = stackalloc float[MaxDivisions + 1];
		upper[0] = 1f / 5;
		row[0] *= 6f / 5;
		for ( int i = 1; i < row.Length; i++ )
		{
			upper[i] = 1 / ((i == row.Length - 1 ? 5 : 4) - upper[i - 1]);
			row[i] = (6 * row[i] - row[i - 1]) * upper[i];
		}

		for ( int i = row.Length - 2; i >= 0; i-- )
			row[i] -= row[i + 1] * upper[i];
	}

	// Interpolate offsets, not absolute positions. An untouched cage is an identity for every kernel.
	Vector3 Offset( Vector3 uvw )
	{
		var d = Divisions;
		Span<float> x = stackalloc float[MaxDivisions + 1];
		Span<float> y = stackalloc float[MaxDivisions + 1];
		Span<float> z = stackalloc float[MaxDivisions + 1];
		var (x0, x1) = Weights( Interpolation, d.x, uvw.x, x );
		var (y0, y1) = Weights( Interpolation, d.y, uvw.y, y );
		var (z0, z1) = Weights( Interpolation, d.z, uvw.z, z );
		var result = Vector3.Zero;
		for ( int k = z0; k <= z1; k++ )
			for ( int j = y0; j <= y1; j++ )
			{
				var row = (k * (d.y + 1) + j) * (d.x + 1);
				var weight = y[j] * z[k];
				for ( int i = x0; i <= x1; i++ )
					result += Offsets[row + i] * (x[i] * weight);
			}
		return result;
	}

	static (int, int) Weights( Kernel kernel, int n, float u, Span<float> weights )
	{
		u = u.Clamp( 0, 1 );
		if ( kernel == Kernel.Bezier )
		{
			// Bernstein basis, built one degree at a time.
			weights.Clear();
			weights[0] = 1;
			for ( int degree = 1; degree <= n; degree++ )
			{
				for ( int i = degree; i > 0; i-- )
					weights[i] = weights[i] * (1 - u) + weights[i - 1] * u;
				weights[0] *= 1 - u;
			}
			return (0, n);
		}

		var cell = Math.Min( (int)(u * n), n - 1 );
		var t = u * n - cell;
		var s = 1 - t;
		if ( kernel == Kernel.Linear )
		{
			weights[cell] = s;
			weights[cell + 1] = t;
			return (cell, cell + 1);
		}

		var spline = kernel == Kernel.BSpline;
		var left = Math.Max( 0, cell - 1 );
		var right = Math.Min( n, cell + 2 );
		weights[left] = spline ? s * s * s / 6 : -t * s * s / 2;
		weights[right] = spline ? t * t * t / 6 : -s * t * t / 2;
		if ( left != cell ) weights[cell] = 0;
		if ( right != cell + 1 ) weights[cell + 1] = 0;
		weights[cell] += spline ? (4 + t * t * (3 * t - 6)) / 6 : 1 - t * t * (2.5f - 1.5f * t);
		weights[cell + 1] += spline ? (4 + s * s * (3 * s - 6)) / 6 : 1 - s * s * (2.5f - 1.5f * s);
		return (left, right);
	}
}
