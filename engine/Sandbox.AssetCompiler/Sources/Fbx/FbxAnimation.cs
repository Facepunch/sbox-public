namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>Samples every take of a file at the rate the file was made at.</summary>
sealed class FbxAnimation( SourceScene scene, FbxDocument document, FbxObjects objects, List<FbxModel> models, DoubleMatrix axes )
{
	const string Position = "Lcl Translation", Rotation = "Lcl Rotation", Scale = "Lcl Scaling", Percent = "DeformPercent";

	sealed record Take( string Name, double Start, double End, bool IsDelta, List<Layer> Layers );

	enum Mode { Replace, Add, Blend }

	sealed class Layer
	{
		public double Weight = 1;
		public FbxCurve WeightCurve;
		public Mode Mode = Mode.Replace;
		public bool ComposesRotation, ComposesScale;
		public readonly Dictionary<(FbxObject Object, string Property), Track> Tracks = [];

		public double WeightAt( double time ) => WeightCurve is null || Mode == Mode.Replace ? Weight : LimitWeight( WeightCurve.At( time, Weight * 100 ) );

		public static double LimitWeight( double percent ) => percent / 100 is var weight && weight > 0.99999 ? 1 : Math.Max( weight, 0 );
	}

	/// <summary>One animated property: up to three curves, and what it is without them.</summary>
	sealed record Track( Double3 Default, FbxCurve X, FbxCurve Y, FbxCurve Z )
	{
		public Double3 At( double time ) => new( X?.At( time, Default.X ) ?? Default.X, Y?.At( time, Default.Y ) ?? Default.Y, Z?.At( time, Default.Z ) ?? Default.Z );
	}

	/// <summary>A property and the layers that animate it.</summary>
	sealed record Animated( string Property, Double3 Rest, (Layer Layer, Track Track, bool IsFirst)[] Tracks );

	readonly Dictionary<FbxObject, FbxCurve> curves = [];

	public void AddAll()
	{
		var takes = document.Version >= 7000 ? ReadStacks() : ReadTakes();
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var morphs = FindMorphs( takes );
		foreach ( var take in takes )
		{
			var clean = new string( [.. take.Name.Select( x => char.IsAsciiLetterOrDigit( x ) || x is '_' or '@' ? x : '_' )] );
			var name = clean;
			for ( var i = 0; !used.Add( name ); i++ ) name = $"{clean}{i}";
			scene.Animations.Add( Sample( take, name, morphs ) );
		}
	}

	double FramesPerSecond()
	{
		ReadOnlySpan<double> rates = [30, 120, 100, 60, 50, 48, 30, 30, 29.97, 29.97, 25, 24, 1000, 23.976, 0, 96, 72, 59.94];

		var mode = objects.Settings.Integer( "TimeMode", 11 );
		var rate = mode == 14 ? objects.Settings.Number( "CustomFrameRate" ) : mode >= 0 && mode < rates.Length ? rates[(int)mode] : 24;
		return rate > 0 ? rate : 30;
	}

	SourceAnimation Sample( Take take, string name, List<(string Name, FbxObject Channel, double Percent)> morphs )
	{
		const int mostFrames = 1 << 20;

		var rate = FramesPerSecond();
		var duration = take.End - take.Start;

		// Times are in whole ticks, which land just past a frame as often as on it
		var frames = duration <= 1 / rate ? 1 : Math.Ceiling( duration * rate - 1e-3 ) + 1;
		if ( !(frames <= mostFrames) ) throw new InvalidDataException( $"The take {take.Name} is {duration:0} seconds long, which can't be right" );

		var animation = new SourceAnimation { Name = name, FramesPerSecond = (float)rate, FrameCount = (int)frames, IsDelta = take.IsDelta };
		SampleBones( take, animation, rate );
		foreach ( var (morph, channel, rest) in morphs )
		{
			var percent = Find( take, channel, Percent, new( rest, 0, 0 ) );
			var values = new float[animation.FrameCount];
			for ( var i = 0; i < values.Length; i++ ) values[i] = (float)(ValueAt( percent, take.Start + i / rate, null ).X * 0.01);
			animation.Morphs.TryAdd( morph, values );
		}
		return animation;
	}

	void SampleBones( Take take, SourceAnimation animation, double rate )
	{
		// Only what bones are under matters
		var needed = new HashSet<FbxModel>();
		foreach ( var model in models )
		{
			if ( !model.IsBone ) continue;
			for ( var up = model; up?.Parent is not null && needed.Add( up ); up = up.Parent ) { }
		}
		var order = models.Where( needed.Contains ).ToArray();
		var index = new Dictionary<FbxModel, int>();
		var parents = new int[order.Length];
		var moves = new (Animated Position, Animated Rotation, Animated Scale)[order.Length];
		var isStill = new bool[order.Length];
		var still = new FbxModel.Placement[order.Length];
		var results = new Transform[order.Length][];
		var root = new FbxModel.Placement( axes, Double3.One, Double3.One );
		for ( var i = 0; i < order.Length; i++ )
		{
			var model = order[i];
			index[model] = i;
			parents[i] = index.GetValueOrDefault( model.Parent, -1 );
			moves[i] = (Find( take, model.Object, Position, model.Rest.Position ), Find( take, model.Object, Rotation, model.Rest.Rotation ), Find( take, model.Object, Scale, model.Rest.Scale ));
			isStill[i] = (parents[i] < 0 || isStill[parents[i]]) && moves[i].Position.Tracks.Length + moves[i].Rotation.Tracks.Length + moves[i].Scale.Tracks.Length == 0;
			if ( isStill[i] ) still[i] = model.Place( model.Rest, parents[i] < 0 ? root : still[parents[i]], parents[i] < 0 );
			if ( model.IsBone ) animation.World[model.Index] = results[i] = new Transform[animation.FrameCount];
		}

		const int framesAtOnce = 32;
		Parallel.For( 0, (animation.FrameCount + framesAtOnce - 1) / framesAtOnce, group =>
		{
			var places = still.ToArray();
			for ( var frame = group * framesAtOnce; frame < Math.Min( (group + 1) * framesAtOnce, animation.FrameCount ); frame++ )
			{
				var time = take.Start + frame / rate;
				for ( var i = 0; i < order.Length; i++ )
				{
					if ( !isStill[i] )
					{
						var pose = new FbxModel.Pose( ValueAt( moves[i].Position, time, order[i] ), ValueAt( moves[i].Rotation, time, order[i] ), ValueAt( moves[i].Scale, time, order[i] ) );
						places[i] = order[i].Place( pose, parents[i] < 0 ? root : places[parents[i]], parents[i] < 0 );
					}
					if ( results[i] is not { } bone ) continue;

					var (position, rotation, scale) = places[i].Matrix.Decompose();
					bone[frame] = new( position.ToVector3(), rotation.ToRotation(), Math.Max( 0.01f, (float)scale.X ) );
				}
			}
		} );
	}

	static Animated Find( Take take, FbxObject target, string property, Double3 rest )
	{
		var tracks = new List<(Layer, Track, bool)>();
		foreach ( var layer in take.Layers )
		{
			if ( layer.Tracks.TryGetValue( (target, property), out var track ) ) tracks.Add( (layer, track, layer == take.Layers[0]) );
		}
		return new( property, rest, [.. tracks] );
	}

	static Double3 ValueAt( Animated animated, double time, FbxModel model )
	{
		var value = animated.Rest;
		foreach ( var (layer, track, isFirst) in animated.Tracks )
		{
			var over = track.At( time );
			if ( isFirst || layer.Mode == Mode.Replace )
			{
				value = over;
				continue;
			}

			var weight = layer.WeightAt( time );
			var isAdded = layer.Mode == Mode.Add;
			if ( layer.ComposesScale && animated.Property == Scale )
			{
				value = PowerOf( value, isAdded ? 1 : 1 - weight ) * PowerOf( over, weight );
			}
			else if ( layer.ComposesRotation && animated.Property == Rotation )
			{
				var order = isAdded ? RotationOrder.XYZ : model.Order;
				var from = DoubleRotation.FromEuler( value, order );
				var to = DoubleRotation.FromEuler( over, order );
				value = (isAdded ? from * DoubleRotation.Slerp( DoubleRotation.Identity, to, weight ) : DoubleRotation.Slerp( from, to, weight )).ToEuler( order );
			}
			else
			{
				value = isAdded ? value + over * weight : value * (1 - weight) + over * weight;
			}
		}
		return value;

		static Double3 PowerOf( Double3 scale, double power ) => power == 1 ? scale : new( SignedPower( scale.X, power ), SignedPower( scale.Y, power ), SignedPower( scale.Z, power ) );

		static double SignedPower( double value, double power ) => value < 0 ? -Math.Pow( -value, power ) : Math.Pow( value, power );
	}

	/// <summary>Every morph target that some take animates, and how far it's on otherwise.</summary>
	List<(string Name, FbxObject Channel, double Percent)> FindMorphs( List<Take> takes )
	{
		var animated = takes.SelectMany( x => x.Layers ).SelectMany( x => x.Tracks.Keys ).Where( x => x.Property == Percent ).Select( x => x.Object ).ToHashSet();
		var found = new List<(string, FbxObject, double)>();
		if ( animated.Count == 0 ) return found;

		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var model in models )
		{
			if ( model.IsBone || !model.IsMesh ) continue;
			foreach ( var channel in ChannelsOf( model.Attribute ) )
			{
				if ( !animated.Contains( channel ) || !names.Add( FbxReader.MorphName( channel.Name ) ) ) continue;

				var rest = channel.Properties.Number( Percent, channel.Node.Find( Percent )?.Number( 0 ) ?? model.Object.Properties.Number( channel.Name ) );
				found.Add( (FbxReader.MorphName( channel.Name ), channel, rest) );
			}
		}
		return found;
	}

	static IEnumerable<FbxObject> ChannelsOf( FbxObject mesh ) => mesh.Parts( "Deformer", "BlendShape" ).SelectMany( x => x.Parts( "Deformer", "BlendShapeChannel" ) );

	/// <summary>What a property that's animated is really of: up to 7.1, a mesh's morph targets are properties of it.</summary>
	static (FbxObject, string) TargetOf( FbxObject target, string property )
	{
		if ( property is Position or Rotation or Scale or Percent ) return (target, property);

		var mesh = target.Class == "Geometry" ? target : target.Parts( "Geometry", "Mesh" ).LastOrDefault();
		return mesh is not null && ChannelsOf( mesh ).FirstOrDefault( x => x.Name == property ) is { } channel ? (channel, Percent) : (target, property);
	}

	List<Take> ReadStacks()
	{
		var takes = new List<Take>();
		foreach ( var stack in objects.All )
		{
			if ( !stack.Is( "AnimationStack" ) ) continue;

			var (start, end) = TimesOf( stack );
			takes.Add( new( stack.Name, start, end, stack.Properties.Integer( "vbDelta" ) != 0, [.. stack.Parts( "AnimationLayer" ).Select( ReadLayer )] ) );
		}
		return takes;
	}

	(double, double) TimesOf( FbxObject stack )
	{
		var properties = stack.Properties;
		foreach ( var kind in (ReadOnlySpan<string>)["Local", "Reference"] )
		{
			if ( properties.Has( $"{kind}Start" ) && properties.Has( $"{kind}Stop" ) ) return (properties.Integer( $"{kind}Start" ) / objects.TicksPerSecond, properties.Integer( $"{kind}Stop" ) / objects.TicksPerSecond);
		}

		// Files from some exporters only have them where older versions did
		var take = document.Root.Find( "Takes" )?.FindAll( "Take" ).FirstOrDefault( x => x.Text( 0 ) == stack.Name );
		return take is null ? default : TimesOf( take );
	}

	(double, double) TimesOf( FbxNode take )
	{
		var times = take.Find( "LocalTime" ) ?? take.Find( "ReferenceTime" );
		return times is null ? default : (times.Integer( 0 ) / objects.TicksPerSecond, times.Integer( 1 ) / objects.TicksPerSecond);
	}

	Layer ReadLayer( FbxObject source )
	{
		var properties = source.Properties;
		var layer = new Layer
		{
			Weight = Layer.LimitWeight( properties.Number( "Weight", 100 ) ),
			Mode = properties.Integer( "BlendMode" ) switch { 0 => Mode.Add, 2 => Mode.Blend, _ => Mode.Replace },
			ComposesRotation = properties.Integer( "RotationAccumulationMode" ) == 0,
			ComposesScale = properties.Integer( "ScaleAccumulationMode" ) == 0,
		};
		foreach ( var node in source.Parts( "AnimationCurveNode" ) )
		{
			var track = ReadTrack( node );
			foreach ( var (target, property) in node.Targets )
			{
				if ( property is null ) continue;
				if ( target == source && property == "Weight" ) layer.WeightCurve = track.X;
				else layer.Tracks[TargetOf( target, property )] = track;
			}
		}
		return layer;
	}

	Track ReadTrack( FbxObject node )
	{
		var parts = new FbxCurve[3];
		foreach ( var (source, property) in node.Sources )
		{
			if ( !source.Is( "AnimationCurve" ) ) continue;
			parts[property switch { "Y" or "d|Y" => 1, "Z" or "d|Z" => 2, _ => 0 }] = CurveOf( source );
		}
		var properties = node.Properties;
		var x = properties.Number( "X", properties.Number( "d|X", properties.Number( $"d|{Percent}" ) ) );
		return new( new( x, properties.Number( "Y", properties.Number( "d|Y" ) ), properties.Number( "Z", properties.Number( "d|Z" ) ) ), parts[0], parts[1], parts[2] );
	}

	FbxCurve CurveOf( FbxObject source )
	{
		// Text files from 7.2 on write tangents as the bits of their floats
		if ( !curves.TryGetValue( source, out var curve ) ) curves[source] = curve = FbxCurve.Read( source.Node, objects.TicksPerSecond, document.IsText && document.Version >= 7200 );
		return curve;
	}

	/// <summary>Files before 7.0 have takes, with every node's channels in them.</summary>
	List<Take> ReadTakes()
	{
		var takes = new List<Take>();
		foreach ( var node in document.Root.Find( "Takes" )?.FindAll( "Take" ) ?? [] )
		{
			var layer = new Layer();
			foreach ( var item in node.FindAll( "Model" ) )
			{
				if ( objects.Find( objects.IdOf( item, 0 ) ) is not { } target ) continue;
				foreach ( var channel in item.FindAll( "Channel" ) )
				{
					if ( channel.Text( 0 ) != "Transform" )
					{
						AddOld( layer, target, channel, channel.Text( 0 ) );
						continue;
					}
					foreach ( var part in channel.FindAll( "Channel" ) )
					{
						if ( part.Text( 0 ) switch { "T" => Position, "R" => Rotation, "S" => Scale, _ => null } is { } property ) AddOld( layer, target, part, property );
					}
				}
			}
			var (start, end) = TimesOf( node );
			takes.Add( new( node.Text( 0 ) ?? "", start, end, false, [layer] ) );
		}
		return takes;
	}

	void AddOld( Layer layer, FbxObject target, FbxNode node, string property )
	{
		if ( property is null ) return;

		var channels = node.Find( "Key" ) is not null || node.Find( "Default" ) is not null ? [node]
			: node.FindAll( "Channel" ).Where( x => x.Find( "Key" ) is not null || x.Find( "Default" ) is not null ).Take( 3 ).ToArray();
		if ( channels.Length == 0 ) return;

		var parts = new FbxCurve[3];
		var defaults = (Span<double>)stackalloc double[3];
		for ( var i = 0; i < channels.Length; i++ )
		{
			defaults[i] = channels[i].Find( "Default" )?.Number( 0 ) ?? 0;
			var at = i == 0 ? 0 : channels[i].Text( 0 ) switch { "Y" => 1, "Z" => 2, _ => 0 };
			if ( channels[i].Find( "Key" ) is not null ) parts[at] = FbxCurve.ReadLegacy( channels[i], objects.TicksPerSecond );
		}
		layer.Tracks[TargetOf( target, property )] = new( new( defaults[0], defaults[1], defaults[2] ), parts[0], parts[1], parts[2] );
	}
}
