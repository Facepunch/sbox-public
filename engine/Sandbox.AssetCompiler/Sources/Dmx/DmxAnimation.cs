using System.Diagnostics.CodeAnalysis;

namespace Sandbox.AssetCompiler.Sources.Dmx;

/// <summary>
/// Samples a clip: channels, each playing a log of keys into a value of an element. Times are in ten thousandths of a
/// second, and everything is rounded to them.
/// </summary>
static class DmxAnimation
{
	const int Second = 10000;

	/// <summary>Adds the file's animation, if it has any. Only the first is ever used.</summary>
	/// <param name="space">What the skeleton's nodes are relative to.</param>
	public static void Add( SourceScene scene, DmxElement root, DmxElement model, Dictionary<DmxElement, int> nodeOf, DoubleTransform space )
	{
		if ( root.Element( "animationList" )?.Elements( "animations" ).FirstOrDefault() is not { } clip ) return;

		var frame = new TimeFrame( clip.Element( "timeFrame" ) );
		var channels = clip.Elements( "channels" ).ToArray();
		var rate = clip.Attributes.TryGetValue( "frameRate", out var given ) ? given switch { float x => x, int x => x, _ => 30f } : 30f;
		if ( rate == 0 ) rate = 30;
		if ( !(rate > 0 && rate < 10000) ) throw new InvalidDataException( $"The animation is at {rate} frames a second" );

		var (start, duration) = (frame.Start, frame.Duration);
		if ( ShotBounds( channels ) is var (first, last) )
		{
			start = frame.ToParent( first );
			duration = frame.ToParent( last ) - start;
		}
		var count = (long)Math.Round( duration / (double)Second * rate, MidpointRounding.AwayFromZero ) + 1;
		if ( count is <= 0 or > 1_000_000 ) throw new InvalidDataException( $"The animation has {count} frames" );

		var times = new int[count];
		for ( var i = 0; i < times.Length; i++ ) times[i] = frame.ToChild( Round( i / rate * Second ) + start );

		var animation = new SourceAnimation { Name = clip.Name, FramesPerSecond = rate, FrameCount = times.Length, IsDelta = clip.Get<bool>( "vbDelta" ) };
		AddBones( animation, scene, root, clip.Element( "skeleton" ) ?? model, channels, nodeOf, space, times );
		AddMorphs( animation, channels, times );
		scene.Animations.Add( animation );
	}

	/// <summary>A clip can say which part of it is wanted, with a switch that's on for that long.</summary>
	static (int First, int Last)? ShotBounds( DmxElement[] channels )
	{
		var channel = Array.Find( channels, x => x.Name.Equals( "ShotBoundsChannel", StringComparison.OrdinalIgnoreCase ) );
		if ( channel is null || !Log<bool>.TryRead( channel, out var log ) || log.Layers is not [.., var (times, values)] ) return null;

		var first = Array.IndexOf( values, true );
		var last = Array.LastIndexOf( values, false );
		return first >= 0 && last > first ? (times[first], times[last]) : null;
	}

	static void AddBones( SourceAnimation animation, SourceScene scene, DmxElement root, DmxElement skeleton, DmxElement[] channels, Dictionary<DmxElement, int> nodeOf, DoubleTransform space, int[] times )
	{
		var positions = new Dictionary<DmxElement, Log<Vector3>>();
		var rotations = new Dictionary<DmxElement, Log<Rotation>>();
		foreach ( var channel in channels )
		{
			if ( channel.Element( "toElement" ) is not { Type: "DmeTransform" } transform ) continue;

			var attribute = channel.Get( "toAttribute", "" );
			if ( attribute.Equals( "position", StringComparison.OrdinalIgnoreCase ) && Log<Vector3>.TryRead( channel, out var position ) ) positions[transform] = position;
			else if ( attribute.Equals( "orientation", StringComparison.OrdinalIgnoreCase ) && Log<Rotation>.TryRead( channel, out var rotation ) ) rotations[transform] = rotation;
		}

		// Source Filmmaker has no joints: whatever moves is a bone
		var isFilmmaker = DmxReader.ExportTags( root )?.Get( "app", "" ).Equals( "sfm", StringComparison.OrdinalIgnoreCase ) ?? false;
		var isInScene = nodeOf.ContainsKey( skeleton.Elements( "children" ).FirstOrDefault() ?? skeleton );

		var worlds = new Dictionary<DmxElement, DoubleTransform[]>();
		var next = new Stack<(DmxElement Dag, DoubleTransform[] Parent)>();
		foreach ( var child in skeleton.Elements( "children" ).Reverse() ) next.Push( (child, null) );
		while ( next.TryPop( out var item ) )
		{
			var (dag, parent) = item;
			var rest = DmxReader.TransformOf( dag );
			var position = dag.Element( "transform" ) is { } transform ? positions.GetValueOrDefault( transform ) : null;
			var rotation = dag.Element( "transform" ) is { } turned ? rotations.GetValueOrDefault( turned ) : null;
			var world = new DoubleTransform[times.Length];
			for ( var i = 0; i < world.Length; i++ )
			{
				var local = new DoubleTransform( position is null ? rest.Position : DmxReader.ToDouble( position.At( times[i] ) ), rotation is null ? rest.Rotation : DmxReader.ToDouble( rotation.At( times[i] ) ) );
				world[i] = (parent is null ? space : parent[i]) * local;
			}
			if ( !worlds.TryAdd( dag, world ) ) throw new InvalidDataException( $"The node {dag.Name} is in more than one place" );

			var node = isInScene ? nodeOf.GetValueOrDefault( dag, -1 ) : scene.FindNode( dag.Name );
			var isJoint = dag.Type == "DmeJoint";
			var isAnimated = isJoint || (isFilmmaker && (IsMoving( position ) || IsMoving( rotation )));
			if ( node >= 0 && isAnimated )
			{
				scene.Nodes[node].IsBone = true;
				animation.World.TryAdd( node, Array.ConvertAll( world, x => x.ToTransform() ) );
			}
			foreach ( var child in dag.Elements( "children" ).Reverse() ) next.Push( (child, world) );
		}

		static bool IsMoving<T>( Log<T> log ) where T : struct => log is not null && !log.IsConstant;
	}

	static void AddMorphs( SourceAnimation animation, DmxElement[] channels, int[] times )
	{
		const string suffix = "_flex_channel";

		foreach ( var channel in channels )
		{
			var isMorph = channel.Get( "channelType", "" ).Equals( "morph", StringComparison.OrdinalIgnoreCase ) || channel.Get( "toAttribute", "" ).Equals( "flexWeight", StringComparison.OrdinalIgnoreCase );
			if ( !isMorph || !Log<float>.TryRead( channel, out var log ) ) continue;

			var end = channel.Name.IndexOf( suffix, StringComparison.Ordinal );
			var name = channel.Element( "toElement" )?.Name ?? (end >= 0 ? channel.Name[..end] : "");
			if ( name.Length > 0 ) animation.Morphs.TryAdd( name, Array.ConvertAll( times, log.At ) );
		}
	}

	static int Round( float time ) => (int)MathF.Floor( time + 0.5f );

	/// <summary>Where a clip is in the time of what it's in.</summary>
	readonly struct TimeFrame( DmxElement element )
	{
		public int Start { get; } = Ticks( element, "start" );
		public int Duration { get; } = Ticks( element, "duration" );
		readonly int offset = Ticks( element, "offset" );
		readonly float scale = element?.Get( "scale", 1f ) is { } given && given != 0 ? given : 1;

		public int ToChild( int time ) => Round( (Math.Clamp( time - Start, 0, Math.Max( Duration, 0 ) ) + offset) * scale );

		public int ToParent( int time ) => Math.Clamp( Round( time / scale ) - offset, 0, Math.Max( Duration, 0 ) ) + Start;
	}

	static int Ticks( DmxElement element, string attribute ) => element is null ? 0 : Ticks( element.Get<TimeSpan>( attribute ) );

	static int Ticks( TimeSpan time ) => (int)Math.Clamp( time.Ticks / (TimeSpan.TicksPerSecond / Second), int.MinValue / 4, int.MaxValue / 4 );

	/// <summary>Keys, in layers of which the topmost that has any at a time is what counts.</summary>
	sealed class Log<T> where T : struct
	{
		public List<(int[] Times, T[] Values)> Layers { get; } = [];

		/// <summary>What it is with no keys.</summary>
		T fallback;

		public static bool TryRead( DmxElement channel, [NotNullWhen( true )] out Log<T> log )
		{
			log = null;
			if ( channel.Element( "log" ) is not { } element ) return false;

			var read = new Log<T> { fallback = element.Get<bool>( "usedefaultvalue" ) ? element.Get( "defaultvalue", None ) : None };
			foreach ( var layer in element.Elements( "layers" ) )
			{
				if ( layer["values"] is not T[] values ) return false;
				var times = Array.ConvertAll( layer.Array<TimeSpan>( "times" ), Ticks );
				if ( times.Length != values.Length )
				{
					var isCompressed = layer.Array<byte>( "compressed" ).Length > 0 || layer.Get<byte[]>( "compressed" ) is { Length: > 0 };
					throw new InvalidDataException( isCompressed ? $"The keys of {channel.Name} are compressed, which can't be read. Export it without" : $"The keys of {channel.Name} are damaged" );
				}
				read.Layers.Add( (times, values) );
			}
			if ( read.Layers.Count == 0 && !element.Type.Contains( TypeName, StringComparison.OrdinalIgnoreCase ) ) return false;
			log = read;
			return true;
		}

		static T None => typeof( T ) == typeof( Rotation ) ? (T)(object)Rotation.Identity : default;

		static string TypeName => default( T ) switch { float => "Float", bool => "Bool", Vector3 => "Vector3", _ => "Quaternion" };

		/// <summary>
		/// Nothing was animated. Filmmaker writes one or two keys for what wasn't touched, and one for every frame of
		/// a pose that's held, which are never quite equal.
		/// </summary>
		public bool IsConstant => Layers.TrueForAll( x => x.Values is [var first, var last] ? IsSame( first, last ) : Array.TrueForAll( x.Values, y => x.Values[0].Equals( y ) ) );

		static bool IsSame( T a, T b )
		{
			const float least = 0.01f;
			return (a, b) switch
			{
				(Vector3 x, Vector3 y ) => x.DistanceSquared( y ) <= least * least,
				(Rotation x, Rotation y ) => x.Distance( y ) <= least,
				_ => a.Equals( b ),
			};
		}

		public T At( int time )
		{
			if ( Layers.Count == 0 ) return fallback;

			var layer = Layers.FindLastIndex( x => x.Times.Length > 0 && time >= x.Times[0] && time <= x.Times[^1] );
			var (times, values) = Layers[Math.Max( layer, 0 )];
			if ( times.Length == 0 ) return fallback;

			var key = Array.BinarySearch( times, time );
			if ( key < 0 ) key = ~key - 1;
			if ( key < 0 ) return values[0];
			while ( key + 1 < times.Length && times[key + 1] == times[key] ) key++;
			if ( key >= times.Length - 1 ) return values[^1];

			var t = (time - times[key]) / (float)(times[key + 1] - times[key]);
			return (values[key], values[key + 1]) switch
			{
				(float a, float b ) => (T)(object)(a + (b - a) * t),
				(Vector3 a, Vector3 b ) => (T)(object)(a + (b - a) * t),
				(Rotation a, Rotation b ) => (T)(object)DoubleRotation.Slerp( DmxReader.ToDouble( a ), DmxReader.ToDouble( b ), t ).ToRotation(),
				_ => values[key],
			};
		}
	}
}
