using System;
using System.Threading;

namespace Editor.TerrainEditor;

/// <summary>
/// Ground worn down by rivers. Rock rises, rain runs down it, and the more water runs over a place the faster it's cut away, which leaves
/// valleys that join into bigger ones with ridges between them. It's worked out over a square, coarsely at first and then finer.
/// </summary>
internal sealed class TerrainErosion
{
	/// <summary>What the rock at a position is like.</summary>
	/// <param name="Rise">How fast it rises. Below zero it's sea, which stays at zero.</param>
	/// <param name="Soft">How fast water cuts it.</param>
	/// <param name="Steepest">The slope it can stand at.</param>
	/// <param name="Creep">How fast soil rounds it off.</param>
	/// <param name="Layers">How many layers there are to a unit of height, every other one softer, or zero.</param>
	/// <param name="Shelf">The slope the softer layers can stand at.</param>
	/// <param name="Tilt">How many layers up it is from where it would be.</param>
	public readonly record struct Rock( float Rise, float Soft, float Steepest, float Creep, float Layers = 0, float Shelf = 0, float Tilt = 0 );

	// How many cells a side each pass has, how many steps it takes and how long those are. The first ones place the valleys
	static readonly (int Side, int Steps, float Time)[] Passes = [(64, 80, 1), (128, 40, 1), (256, 25, 1), (512, 12, 0.5f), (1024, 5, 0.3f)];

	readonly int _side;
	readonly float _extent;
	readonly Vector4[] _cells;

	/// <summary>How high its highest ground is.</summary>
	public float Highest { get; }

	/// <param name="extent">How far across the square is. Its middle's at zero.</param>
	/// <param name="most">The most cells a side to work it out in.</param>
	/// <param name="start">The height at a position to begin with.</param>
	/// <param name="rock">The rock at a position.</param>
	/// <param name="progress">Called with how much is done, up to 1.</param>
	/// <param name="cancel">Stops it with an exception.</param>
	public TerrainErosion( float extent, int most, Func<float, float, float> start, Func<float, float, Rock> rock, Action<float> progress, CancellationToken cancel )
	{
		var passes = Passes.Where( x => x.Side <= most ).ToArray();
		float all = passes.Sum( x => (float)x.Side * x.Side * x.Steps ), done = 0;

		_extent = extent;
		float[] heights = null;
		Pass pass = null;
		foreach ( var (side, steps, time) in passes )
		{
			var (from, fromSide) = (heights, _side);
			float cell = extent / side;
			var rocks = new Rock[side * side];
			heights = new float[side * side];
			Parallel.For( 0, side, y =>
			{
				for ( int x = 0; x < side; x++ )
				{
					float atX = (x + 0.5f) * cell - extent / 2, atY = (y + 0.5f) * cell - extent / 2;
					rocks[y * side + x] = rock( atX, atY );
					heights[y * side + x] = from is null ? start( atX, atY ) : Between( from, fromSide, (x + 0.5f) * fromSide / side - 0.5f, (y + 0.5f) * fromSide / side - 0.5f );
				}
			} );

			_side = side;
			pass = new Pass( side, cell, rocks, heights );
			for ( int i = 0; i < steps; i++ )
			{
				cancel.ThrowIfCancellationRequested();
				pass.Step( time );
				progress?.Invoke( (done += (float)side * side) / all );
			}
		}

		Highest = heights.Max();
		_cells = Describe( heights, pass.Flow, _side, extent / _side );
	}

	/// <summary>The ground at a position: its height, its slope, how far it's below what's around it, and the area that drains through it.</summary>
	public Vector4 At( float x, float y )
	{
		x = (x / _extent + 0.5f) * _side - 0.5f;
		y = (y / _extent + 0.5f) * _side - 0.5f;
		int left = (int)MathF.Floor( x ), top = (int)MathF.Floor( y );
		Span<float> across = stackalloc float[4], down = stackalloc float[4];
		Weigh( x - left, across );
		Weigh( y - top, down );

		var sum = Vector4.Zero;
		for ( int j = 0; j < 4; j++ )
		{
			int row = Math.Clamp( top - 1 + j, 0, _side - 1 ) * _side;
			var line = Vector4.Zero;
			for ( int i = 0; i < 4; i++ ) line += _cells[row + Math.Clamp( left - 1 + i, 0, _side - 1 )] * across[i];
			sum += line * down[j];
		}

		return sum;
	}

	static Vector4[] Describe( float[] heights, float[] flow, int side, float cell )
	{
		// What's around a place is as far away however many cells there are
		int reach = Math.Max( side * 3 / 1024, 1 );
		var cells = new Vector4[side * side];
		Parallel.For( 0, side, y =>
		{
			float At( int x, int y ) => heights[Math.Clamp( y, 0, side - 1 ) * side + Math.Clamp( x, 0, side - 1 )];
			for ( int x = 0; x < side; x++ )
			{
				var height = At( x, y );
				float across = At( x + 1, y ) - At( x - 1, y ), down = At( x, y + 1 ) - At( x, y - 1 );
				var around = (At( x - reach, y ) + At( x + reach, y ) + At( x, y - reach ) + At( x, y + reach )) / 4;
				cells[y * side + x] = new( height, MathF.Sqrt( across * across + down * down ) / (cell * 2), (around - height) / (reach * cell), flow[y * side + x] );
			}
		} );
		return cells;
	}

	static float Between( float[] from, int side, float x, float y )
	{
		int left = (int)MathF.Floor( x ), top = (int)MathF.Floor( y );
		Span<float> across = stackalloc float[4], down = stackalloc float[4];
		Weigh( x - left, across );
		Weigh( y - top, down );

		float sum = 0;
		for ( int j = 0; j < 4; j++ )
		{
			int row = Math.Clamp( top - 1 + j, 0, side - 1 ) * side;
			for ( int i = 0; i < 4; i++ ) sum += from[row + Math.Clamp( left - 1 + i, 0, side - 1 )] * across[i] * down[j];
		}

		return sum;
	}

	// How much of each of the four values around a place makes a smooth curve there
	static void Weigh( float at, Span<float> weights )
	{
		float left = 1 - at;
		weights[0] = left * left * left / 6;
		weights[1] = (3 * at * at * at - 6 * at * at + 4) / 6;
		weights[2] = (3 * left * left * left - 6 * left * left + 4) / 6;
		weights[3] = at * at * at / 6;
	}

	sealed class Pass
	{
		// Cells are sorted by height into this many
		const int Buckets = 1 << 16;

		static readonly int[] StepX = [1, -1, 0, 0, 1, 1, -1, -1], StepY = [0, 0, 1, -1, 1, -1, 1, -1];

		enum State : byte { Dry, Waiting, Routed }

		readonly int _side;
		readonly float _cell;
		readonly Rock[] _rocks;
		readonly float[] _heights, _smooth;

		// Where in its cell each one's point is. A regular grid would have water run straight along it
		readonly Vector2[] _points;

		readonly int[] _order, _to, _next;
		readonly int[] _first = new int[Buckets], _last = new int[Buckets];
		readonly float[] _far, _water;
		readonly State[] _states;

		/// <summary>The area that drains through each cell.</summary>
		public float[] Flow { get; }

		public Pass( int side, float cell, Rock[] rocks, float[] heights )
		{
			int count = side * side;
			(_side, _cell, _rocks, _heights) = (side, cell, rocks, heights);
			(_smooth, _far, _water, Flow) = (new float[count], new float[count], new float[count], new float[count]);
			(_order, _to, _next, _states, _points) = (new int[count], new int[count], new int[count], new State[count], new Vector2[count]);
			for ( int i = 0; i < count; i++ )
			{
				var random = TerrainShape.Mix( (uint)i * 0x9E3779B1u ^ 0x85EBCA77u );
				_points[i] = new Vector2( i % side, i / side ) + new Vector2( random & 0xFFFF, random >> 16 ) * (0.7f / 0xFFFF);
			}
		}

		public void Step( float time )
		{
			Route();
			Rain();
			Cut( time );
			Creep( time );
		}

		// Find where water goes from each cell, from the lowest up. It leaves by the edges and the sea, and fills hollows until it runs out
		void Route()
		{
			var scale = (Buckets - 1) / MathF.Max( _heights.Max(), 1e-6f );
			Array.Fill( _first, -1 );
			Array.Clear( _states );

			void Reach( int cell, float water, int from )
			{
				(_states[cell], _water[cell], _to[cell], _next[cell]) = (State.Waiting, water, from, -1);
				int bucket = Math.Clamp( (int)(water * scale), 0, Buckets - 1 );
				if ( _first[bucket] < 0 ) _first[bucket] = cell;
				else _next[_last[bucket]] = cell;
				_last[bucket] = cell;
			}

			for ( int i = 0; i < _heights.Length; i++ )
			{
				int x = i % _side, y = i / _side;
				if ( x == 0 || y == 0 || x == _side - 1 || y == _side - 1 || _rocks[i].Rise < 0 ) Reach( i, _heights[i], i );
			}

			int count = 0;
			for ( int bucket = 0; bucket < Buckets; bucket++ )
			{
				for ( int cell = _first[bucket]; cell >= 0; cell = _next[cell] )
				{
					_order[count++] = cell;
					_states[cell] = State.Routed;
					var leaves = _to[cell] == cell;
					int x = cell % _side, y = cell / _side;
					float steepest = 0;
					for ( int i = 0; i < 8; i++ )
					{
						int besideX = x + StepX[i], besideY = y + StepY[i];
						if ( (uint)besideX >= (uint)_side || (uint)besideY >= (uint)_side ) continue;

						int beside = besideY * _side + besideX;
						if ( _states[beside] == State.Dry ) Reach( beside, MathF.Max( _heights[beside], _water[cell] ), cell );
						else if ( _states[beside] == State.Routed && !leaves )
						{
							var slope = (_water[cell] - _water[beside]) / Vector2.Distance( _points[cell], _points[beside] );
							if ( slope > steepest ) (steepest, _to[cell]) = (slope, beside);
						}
					}

					_far[cell] = Vector2.Distance( _points[cell], _points[_to[cell]] ) * _cell;
				}
			}
		}

		void Rain()
		{
			Array.Fill( Flow, _cell * _cell );
			for ( int i = _order.Length - 1; i >= 0; i-- )
			{
				int cell = _order[i];
				if ( _to[cell] != cell ) Flow[_to[cell]] += Flow[cell];
			}
		}

		// Each cell after the one it drains to, so it's steady however long the step is
		void Cut( float time )
		{
			foreach ( var cell in _order )
			{
				if ( _to[cell] == cell ) continue;

				var rock = _rocks[cell];
				var below = _heights[_to[cell]];
				var cut = rock.Soft * time * MathF.Sqrt( Flow[cell] ) / _far[cell];
				var height = (_heights[cell] + rock.Rise * time + cut * below) / (1 + cut);

				var steepest = rock.Steepest;
				if ( rock.Layers > 0 )
				{
					var layer = below * rock.Layers + rock.Tilt;
					if ( layer - MathF.Floor( layer ) > 0.6f ) steepest = rock.Shelf;
				}

				_heights[cell] = MathF.Min( height, below + steepest * _far[cell] );
			}
		}

		void Creep( float time )
		{
			Parallel.For( 1, _side - 1, y =>
			{
				for ( int i = y * _side + 1; i < (y + 1) * _side - 1; i++ )
				{
					var amount = _rocks[i].Rise < 0 ? 0 : MathF.Min( _rocks[i].Creep * time / (_cell * _cell), 0.2f );
					_smooth[i] = _heights[i] + amount * (_heights[i - 1] + _heights[i + 1] + _heights[i - _side] + _heights[i + _side] - 4 * _heights[i]);
				}
			} );
			for ( int y = 1; y < _side - 1; y++ ) Array.Copy( _smooth, y * _side + 1, _heights, y * _side + 1, _side - 2 );
		}
	}
}
