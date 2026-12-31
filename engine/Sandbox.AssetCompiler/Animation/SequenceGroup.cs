namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Everything that can be played by name, and how it's put together: blends of clips by pose parameters, layers on top, and
/// which bones it's for.
/// </summary>
sealed class SequenceGroup
{
	/// <summary>The weight list of what doesn't move any bones.</summary>
	const string NoBones = "_empty_anim_weightlist";

	readonly CompileContext context;
	readonly ModelAnimation model;
	readonly Dictionary<string, ModelClipBuild> clips;
	readonly HashSet<string> playable;

	readonly NameList references = new( lowerCase: true );
	readonly NameList bones = new();
	readonly NameList weightLists = new();
	readonly NameList parameters = new();
	readonly Kv3ArrayValue weights = [];
	readonly List<ModelPoseParameter> ranges = [];

	/// <summary>Names in the order they're first used, found in any case.</summary>
	sealed class NameList( bool lowerCase = false )
	{
		readonly Dictionary<string, int> indices = new( StringComparer.OrdinalIgnoreCase );
		readonly List<string> names = [];

		public int Find( string name ) => indices.GetValueOrDefault( name ?? "", -1 );

		public int Add( string name )
		{
			if ( indices.TryGetValue( name, out var index ) ) return index;
			names.Add( lowerCase ? name.ToLowerInvariant() : name );
			return indices[name] = names.Count - 1;
		}

		public int Count => names.Count;

		public Kv3Value ToKv3() => Kv3Format.List( names, x => x );
	}

	/// <summary>What a sequence plays. The names go by rows first.</summary>
	readonly record struct Blend( string[] Names, int[] Size, int[] Parameters, IReadOnlyList<float> Rows, IReadOnlyList<float> Columns );

	SequenceGroup( CompileContext context, ModelAnimation model, IReadOnlyList<ModelClipBuild> clips )
	{
		this.context = context;
		this.model = model;
		this.clips = clips.ToDictionary( x => x.Clip.Name, StringComparer.OrdinalIgnoreCase );
		playable = model.Sequences.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>Null if nothing can be played, and there's nothing to play it with.</summary>
	public static Kv3ObjectValue Write( CompileContext context, ModelAnimation model, IReadOnlyList<ModelClipBuild> clips ) => new SequenceGroup( context, model, clips ).Write();

	Kv3ObjectValue Write()
	{
		foreach ( var parameter in model.PoseParameters ) Add( parameter );
		AddWeightList( new( "default", 1, [], 1 ) );
		foreach ( var list in model.WeightLists )
		{
			if ( weightLists.Find( list.Name ) >= 0 ) context.Warning( $"There's already a weight list called \"{list.Name}\"", list.Name );
			else AddWeightList( list );
		}

		var folders = new Kv3ObjectValue();
		foreach ( var folder in model.Sequences.Where( x => !string.IsNullOrEmpty( x.Folder ) ).GroupBy( x => x.Folder ) )
			folders.Add( folder.Key, Kv3Format.List( folder, x => x.Name ) );

		// Names of what's played come before those only layers play
		var blends = new List<(ModelSequence Sequence, Blend Blend)>();
		foreach ( var sequence in model.Sequences )
		{
			if ( BlendOf( sequence ) is not { } blend ) continue;
			references.Add( sequence.Name );
			foreach ( var name in blend.Names ) references.Add( name );
			blends.Add( (sequence, blend) );
		}

		var sequences = Kv3Format.List( blends, x => ToKv3( x.Sequence, x.Blend ) );
		if ( blends.Count == 0 && parameters.Count == 0 && weightLists.Count == 1 && folders.Members.Count == 0 ) return null;

		return new()
		{
			{ "m_sName", $"!embedded_sequence_data!{model.Path}" },
			{ "m_nFlags", 0 },
			{ "m_localSequenceNameArray", references.ToKv3() },
			{ "m_localS1SeqDescArray", sequences },
			{ "m_localMultiSeqDescArray", new Kv3ArrayValue() },
			{ "m_localSynthAnimDescArray", new Kv3ArrayValue() },
			{ "m_localCmdSeqDescArray", new Kv3ArrayValue() },
			{ "m_localBoneMaskArray", weights },
			{ "m_localBoneNameArray", bones.ToKv3() },
			{ "m_localNodeName", "" },
			{
				"m_localPoseParamArray", Kv3Format.List( ranges, x => new Kv3ObjectValue
				{
					{ "m_sName", x.Name },
					{ "m_flStart", x.Min },
					{ "m_flEnd", x.Max },
					{ "m_flLoop", x.Loop },
					{ "m_bLooping", x.IsLooping },
				} )
			},
			{ "m_keyValues", folders.Members.Count > 0 ? new Kv3ObjectValue { { "faceposer_folders", folders } } : Kv3NullValue.Instance },
			{ "m_localIKAutoplayLockArray", new Kv3ArrayValue() },
		};
	}

	/// <summary>Ones with the same name are one, with room for both.</summary>
	void Add( ModelPoseParameter parameter )
	{
		var index = parameters.Find( parameter.Name );
		if ( index < 0 )
		{
			parameters.Add( parameter.Name );
			ranges.Add( parameter );
			return;
		}
		var before = ranges[index];
		if ( before.IsLooping != parameter.IsLooping ) context.Warning( $"The pose parameter \"{parameter.Name}\" is in the model twice, and only one of them is looping", parameter.Name );
		ranges[index] = before with { Min = MathF.Min( before.Min, parameter.Min ), Max = MathF.Max( before.Max, parameter.Max ) };
	}

	/// <summary>Only bones that have a weight of their own are written. The engine gives the ones under them the same.</summary>
	int AddWeightList( ModelWeightList list )
	{
		var given = new float?[model.Skeleton.Count];
		foreach ( var (bone, weight) in list.Weights )
		{
			if ( model.Skeleton.Find( bone ) is >= 0 and var index ) given[index] ??= weight;
		}
		var used = Enumerable.Range( 0, given.Length ).Where( x => given[x] is not null ).ToArray();
		var morphs = MathF.Max( 0, list.MorphDefault );
		weights.Add( new Kv3ObjectValue
		{
			{ "m_sName", list.Name },
			{ "m_nLocalBoneArray", Kv3Format.List( used, x => bones.Add( model.Skeleton.Names[x] ) ) },
			{ "m_flBoneWeightArray", Kv3Format.List( used, x => given[x].Value ) },
			{ "m_flDefaultMorphCtrlWeight", morphs },
			{
				"m_morphCtrlWeightArray", Kv3Format.List( (list.MorphWeights ?? []).Where( x => x.Weight != morphs ).OrderBy( x => x.Morph, StringComparer.Ordinal ),
					x => new Kv3ArrayValue { x.Morph, x.Weight } )
			},
		} );
		return weightLists.Add( list.Name );
	}

	/// <summary>Null if it's a blend of nothing, after warning about that.</summary>
	Blend? BlendOf( ModelSequence sequence )
	{
		if ( sequence is EmptySequence ) return new( [], [0, 0], [-1, -1], [], [] );
		if ( sequence is not BlendSequence blend ) return new( [clips[sequence.Name].Name], [1, 1], [-1, -1], [0], [0] );

		Blend? Drop( string why )
		{
			context.Warning( $"It can't be played, because {why}", sequence.Name );
			return null;
		}

		var (rows, columns) = (blend.Rows.Count, blend.Columns.Count);
		var isFlat = string.IsNullOrEmpty( blend.ColumnParameter );
		int[] by = [parameters.Find( blend.RowParameter ), isFlat ? -1 : parameters.Find( blend.ColumnParameter )];
		if ( by[0] < 0 || (!isFlat && by[1] < 0) ) return Drop( $"the model has no pose parameter called \"{(by[0] < 0 ? blend.RowParameter : blend.ColumnParameter)}\"" );
		if ( isFlat && columns > 1 ) return Drop( "it has columns, and no pose parameter for them" );
		if ( rows == 0 || columns == 0 ) return Drop( "it has no animations" );
		if ( blend.Names.Count != rows || blend.Names.Any( x => x.Count != columns ) ) return Drop( $"it doesn't have {rows} rows of {columns} animations" );

		var names = new string[rows * columns];
		for ( var i = 0; i < names.Length; i++ )
		{
			names[i] = blend.Names[i % rows][i / rows];
			if ( string.IsNullOrEmpty( names[i] ) ) return Drop( $"it has no animation at row {i % rows}, column {i / rows}" );
			if ( !playable.Contains( names[i] ) ) context.Warning( $"\"{names[i]}\", which it blends, isn't in the model", sequence.Name );
		}
		return new( names, [rows, columns], by, blend.Rows, blend.Columns );
	}

	Kv3Value ToKv3( ModelSequence sequence, Blend blend )
	{
		var (rows, columns) = (blend.Size[0], blend.Size[1]);
		var (isBoth, isEither) = (rows > 1 && columns > 1, rows > 1);
		var layers = Layers( sequence );
		var cycle = -1;
		if ( sequence.Cycle is { PoseParameter: { Length: > 0 } parameter } && (cycle = parameters.Find( parameter )) < 0 )
			context.Warning( $"It plays from its start, because the pose parameter to play it by, \"{parameter}\", isn't in the model", sequence.Name );

		var foot = sequence is ModelClip ? clips[sequence.Name].FootMotion : new Kv3ArrayValue();
		return new Kv3ObjectValue
		{
			{ "m_sName", sequence.Name },
			{
				"m_flags", new Kv3ObjectValue
				{
					{ "m_bLooping", sequence.IsLooping },
					{ "m_bSnap", sequence.FadeInTime == 0 && sequence.FadeOutTime == 0 },
					{ "m_bAutoplay", sequence.IsAutoLayer },
					{ "m_bPost", false },
					{ "m_bHidden", sequence.IsHidden },
					{ "m_bMulti", blend.Names.Length > 1 },
					{ "m_bLegacyDelta", sequence.IsDelta },
					{ "m_bLegacyWorldspace", sequence.IsWorldSpace },
					{ "m_bLegacyCyclepose", false },
					{ "m_bLegacyRealtime", sequence.Cycle is { PoseParameter: null or "" } },
					{ "m_bModelDoc", true },
				}
			},
			{
				"m_fetch", new Kv3ObjectValue
				{
					{
						"m_flags", new Kv3ObjectValue
						{
							{ "m_bRealtime", false },
							{ "m_bCylepose", false },
							{ "m_b0D", !isEither },
							{ "m_b1D", isEither && !isBoth },
							{ "m_b2D", isBoth && !(rows > 2 && columns > 2) },
							{ "m_b2D_TRI", isBoth && rows > 2 && columns > 2 },
						}
					},
					{ "m_localReferenceArray", Kv3Format.List( blend.Names, x => references.Add( x ) ) },
					{ "m_nGroupSize", Kv3Format.List( blend.Size, x => x ) },
					{ "m_nLocalPose", Kv3Format.List( blend.Parameters, x => x ) },

					// Where each of the names is, rather than each row and column
					{ "m_poseKeyArray0", Kv3Format.List( Enumerable.Range( 0, blend.Names.Length ), x => blend.Rows[x % rows] ) },
					{ "m_poseKeyArray1", Kv3Format.List( Enumerable.Range( 0, blend.Names.Length ), x => blend.Columns[x / rows] ) },
					{ "m_nLocalCyclePoseParameter", cycle },
					{ "m_bCalculatePoseParameters", false },
				}
			},
			{ "m_nLocalWeightlist", WeightListOf( sequence ) },
			{ "m_autoLayerArray", layers },
			{ "m_IKLockArray", IkHolds( sequence ) },
			{ "m_transition", new Kv3ObjectValue { { "m_flFadeInTime", sequence.FadeInTime }, { "m_flFadeOutTime", sequence.FadeOutTime } } },
			{ "m_SequenceKeys", Keys( sequence ) },
			{ "m_keyValueText", "" },
			{ "m_activityArray", Activities( sequence ) },
			{ "m_footMotion", foot },
		};
	}

	/// <summary>The number of a weight list, or 0, which is every bone, if there's none called that.</summary>
	int FindWeightList( string name, ModelSequence sequence )
	{
		if ( string.IsNullOrEmpty( name ) ) return 0;
		var index = weightLists.Find( name );
		if ( index < 0 ) context.Warning( $"The model has no weight list called \"{name}\"", sequence.Name );
		return Math.Max( 0, index );
	}

	int WeightListOf( ModelSequence sequence )
	{
		var index = FindWeightList( sequence.WeightList, sequence );
		if ( index > 0 || sequence is not (EmptySequence or MorphAnimation) ) return index;
		return weightLists.Find( NoBones ) is >= 0 and var none ? none : AddWeightList( new( NoBones, 0, [], 1 ) );
	}

	Kv3Value Layers( ModelSequence sequence )
	{
		var layers = new Kv3ArrayValue();
		foreach ( var layer in sequence.Layers )
		{
			var parameter = -1;
			if ( !playable.Contains( layer.Sequence ?? "" ) )
			{
				context.Warning( $"The layer \"{layer.Sequence}\" isn't in the model", sequence.Name );
				continue;
			}
			if ( layer.PoseParameter is not null && (parameter = parameters.Find( layer.PoseParameter )) < 0 )
			{
				context.Warning( $"The layer \"{layer.Sequence}\" is by a pose parameter that isn't in the model, \"{layer.PoseParameter}\"", sequence.Name );
				continue;
			}

			var span = SpanOf( layer, sequence );
			layers.Add( new Kv3ObjectValue
			{
				{ "m_nLocalReference", references.Add( layer.Sequence ) },
				{ "m_nLocalPose", parameter },
				{
					"m_flags", new Kv3ObjectValue
					{
						{ "m_bSpline", layer.Ease },
						{ "m_bXFade", layer.CrossFade },
						{ "m_bNoBlend", layer.NoBlend },
						{ "m_bLocal", layer.LocalSpace },
						{ "m_bPose", parameter >= 0 },
						{ "m_bFetchFrame", false },
						{ "m_bSubtract", false },
					}
				},
				{ "m_start", span.Start },
				{ "m_peak", span.Peak },
				{ "m_tail", span.Tail },
				{ "m_end", span.End },
			} );
		}
		return layers;
	}

	/// <summary>0 for a blend, which has none of its own.</summary>
	int FramesOf( ModelSequence sequence ) => sequence switch
	{
		ModelClip => clips[sequence.Name].FrameCount,
		EmptySequence empty => empty.FrameCount,
		_ => 0,
	};

	/// <summary>In parts of the whole, in order. All 0 is all along.</summary>
	LayerSpan SpanOf( ModelLayer layer, ModelSequence sequence )
	{
		if ( layer.Span is not { } span ) return default;
		if ( layer.PoseParameter is null )
		{
			if ( span == default || span == new LayerSpan( -1, -1, -1, -1 ) ) return default;
			var frames = FramesOf( sequence );
			if ( frames == 0 ) context.Warning( $"The layer \"{layer.Sequence}\" is played all along, because a blend has no frames for it to be between", sequence.Name );
			if ( frames <= 1 ) return default;

			// It can go on until a frame after the last, so it's still there on that one
			float last = frames - 1;
			var from = Math.Clamp( span.Start, 0, last );
			var peak = Math.Clamp( span.Peak, from, last );
			var tail = Math.Clamp( span.Tail, peak, last + 1 );
			return new( from / last, peak / last, tail / last, Math.Clamp( span.End, tail, last + 1 ) / last );
		}

		var full = MathF.Max( span.Peak, span.Start );
		var less = MathF.Max( span.Tail, full );
		return new( span.Start, full, less, MathF.Max( span.End, less ) );
	}

	Kv3Value IkHolds( ModelSequence sequence )
	{
		var holds = new Kv3ArrayValue();
		foreach ( var hold in sequence.IkHolds )
		{
			var chain = model.IkChains.FirstOrDefault( x => x.Name.Equals( hold.Chain, StringComparison.OrdinalIgnoreCase ) );
			if ( chain is null || string.IsNullOrEmpty( chain.EndBone ) )
			{
				context.Warning( chain is null ? $"There's no IK chain called \"{hold.Chain}\" to hold" : $"The IK chain \"{hold.Chain}\" has no bone at its end to hold", sequence.Name );
				continue;
			}
			if ( chain.JointCount != 3 ) context.Warning( $"The IK chain \"{hold.Chain}\" has {chain.JointCount} joints. Holding one only works well with 3", sequence.Name );
			holds.Add( new Kv3ObjectValue { { "m_nLocalBone", bones.Add( chain.EndBone ) }, { "m_flPosWeight", hold.PositionWeight }, { "m_flAngleWeight", hold.RotationWeight } } );
		}
		return holds;
	}

	static Kv3Value Keys( ModelSequence sequence )
	{
		var keys = (Kv3ObjectValue)sequence.Keys?.Clone() ?? new();
		if ( sequence is EmptySequence empty )
			keys.Add( "keyvalues", new Kv3ObjectValue { { "numframes", empty.FrameCount }, { "fps", (float)empty.FramesPerSecond } } );
		return keys.Members.Count > 0 ? keys : Kv3NullValue.Instance;
	}

	/// <summary>What the game can ask for the sequence by, and what makes it the better choice.</summary>
	public static Kv3Value Activities( ModelSequence sequence )
	{
		if ( string.IsNullOrEmpty( sequence.Activity ) ) return new Kv3ArrayValue();
		return Kv3Format.List( [(Name: sequence.Activity, Weight: sequence.ActivityWeight), .. sequence.ActivityModifiers], x => new Kv3ObjectValue
		{
			{ "m_name", x.Name },
			{ "m_nActivity", 0 },
			{ "m_nFlags", 0 },
			{ "m_nWeight", x.Weight },
		} );
	}
}
