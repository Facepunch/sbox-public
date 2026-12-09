using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;

namespace Sandbox.MovieMaker;

#nullable enable

[JsonConverter( typeof( MovieProjectConverter ) )]
partial class MovieProject : IJsonPopulator
{
	internal sealed record Model(
		int SampleRate, string? Icon, Color? Color,
		MovieTime? Duration, VideoExportConfig? ExportConfig,
		ImmutableDictionary<Guid, ProjectTrackModel> Tracks,
		ImmutableHashSet<MovieResource>? References );

	/// <inheritdoc />
	public JsonNode Serialize() => JsonSerializer.SerializeToNode( Snapshot(), Json.options )!;

	internal Model Snapshot()
	{
		using var scope = MovieSerializationContext.Push();

		return new Model(
			SampleRate, Icon, Color,
			SavedDuration, ExportConfig,
			Tracks
				.Where( x => x is not ProjectSequenceTrack { IsPlaceholder: true } )
				.ToImmutableDictionary( x => x.Id, x => x.Serialize( Json.options ) ),
			Tracks.OfType<ProjectSequenceTrack>().SelectMany( x => x.References ).ToImmutableHashSet() );
	}

	internal void Restore( Model model )
	{
		using var scope = MovieSerializationContext.Push();

		SampleRate = model.SampleRate;
		Icon = model.Icon ?? "movie";
		Color = model.Color ?? Color.Gray;
		ExportConfig = model.ExportConfig;

		_rootTrackList.Clear();
		_trackDict.Clear();
		_trackList.Clear();
		_tracksChanged = true;

		var addedTracks = new Dictionary<Guid, IProjectTrack?>();

		foreach ( var (id, trackModel) in model.Tracks )
		{
			try
			{
				switch ( trackModel )
				{
					case ProjectReferenceTrackModel refModel:
						addedTracks[id] = IProjectReferenceTrack.Create( this, id, refModel.Name, refModel.TargetType );
						break;

					case ProjectPropertyTrackModel propertyModel:
						addedTracks[id] = IProjectPropertyTrack.Create( this, id, propertyModel.Name, propertyModel.TargetType );
						break;

					case ProjectSequenceTrackModel sequenceModel:
						addedTracks[id] = new ProjectSequenceTrack( this, id, sequenceModel.Name );
						break;

					default:
						throw new NotImplementedException();
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( ex, $"Exception when deserializing track \"{trackModel.Name}\"" );

				addedTracks[id] = null;
			}
		}

		// Register every track before linking parents so restoration uses the same ownership
		// and cycle checks as an interactive reparent operation.
		foreach ( var track in addedTracks.Values )
		{
			if ( track is not null ) AddTrackInternal( track, null );
		}

		foreach ( var (id, trackModel) in model.Tracks )
		{
			if ( addedTracks[id] is not { } addedTrack || trackModel.ParentId is not { } parentId ) continue;
			if ( !addedTracks.TryGetValue( parentId, out var parentTrack ) )
				throw new JsonException( $"Movie track '{trackModel.Name}' refers to a missing parent." );

			// Parent failed to load: drop this track and everything under it.
			if ( parentTrack is null )
			{
				addedTrack.Remove();
				addedTracks[id] = null;
				continue;
			}

			try
			{
				SetParent( addedTrack, parentTrack );
			}
			catch ( ArgumentException ex )
			{
				throw new JsonException( $"Movie track '{trackModel.Name}' has an invalid parent.", ex );
			}
		}

		foreach ( var (id, trackModel) in model.Tracks )
		{
			var addedTrack = addedTracks[id];

			addedTrack?.Deserialize( trackModel, Json.options );
		}
	}

	/// <inheritdoc />
	public void Deserialize( JsonNode node )
	{
		// Authoring graphs are local/host data. Untrusted peers may send validated compiled animation.
		Json.AssertCanDeserializeScripts();
		UpgradeLegacySources( node );

		Restore( node.Deserialize<Model>( Json.options )! );
	}

	private record LegacySourceClipModel( MovieClip Clip, JsonObject? Metadata );

	private record LegacySourceRefModel( Guid Source, int TrackIndex, int BlockIndex,
		[property: JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )] MovieTransform Transform = default,
		[property: JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingDefault )] MovieTime SmoothingSize = default );

	/// <summary>
	/// We used to store recorded clips in a separate section, but now the
	/// recordings are just stored as normal track data.
	/// </summary>
	private static void UpgradeLegacySources( JsonNode node )
	{
		var options = Json.options;

		var sourceModels = node["Sources"]?.Deserialize<ImmutableDictionary<Guid, LegacySourceClipModel>>( options );

		if ( sourceModels is not { Count: > 0 } ) return;

		if ( node[nameof( Model.Tracks )] is not JsonObject { Count: > 0 } tracksNode ) return;

		foreach ( var (_, trackNode) in tracksNode )
		{
			if ( trackNode?[nameof( ProjectPropertyTrackModel.Blocks )] is not JsonArray { Count: > 0 } blockNodes ) continue;

			foreach ( var blockNode in blockNodes )
			{
				if ( blockNode?[nameof( PropertyBlock<>.Signal )] is JsonObject signalNode )
				{
					blockNode[nameof( PropertyBlock<>.Signal )] = UpgradeLegacySources( signalNode, sourceModels, options );
				}
			}
		}
	}

	private static IEnumerable<string> NestedSignalPropertyNames { get; } = ["Signal", "First", "Second"];

	private static JsonObject UpgradeLegacySources( JsonObject signalNode, IReadOnlyDictionary<Guid, LegacySourceClipModel> sourceModels, JsonSerializerOptions options )
	{
		if ( signalNode["$type"]?.GetValue<string>() == "Source" )
		{
			try
			{
				var sourceRefModel = signalNode.Deserialize<LegacySourceRefModel>( options )!;
				var sourceClipModel = sourceModels[sourceRefModel.Source];
				var sourceTrack = (ICompiledPropertyTrack)sourceClipModel.Clip.Tracks[sourceRefModel.TrackIndex];
				var sourceBlock = sourceTrack.Blocks[sourceRefModel.BlockIndex];

				switch ( sourceBlock )
				{
					case ICompiledConstantBlock constBlock:
						return new JsonObject
						{
							{ "$id", signalNode["$id"]?.GetValue<int>() },
							{ "$type", "Constant" },
							{ "Value", constBlock.Serialized }
						};

					case ICompiledSampleBlock:
						{
							var sourceNode = (JsonObject)JsonSerializer.SerializeToNode( sourceBlock, sourceBlock.GetType(), options )!;

							sourceNode.Insert( 1, "$type", "Samples" );

							// Smoothing is now a separate operator

							if ( sourceRefModel.SmoothingSize.IsPositive )
							{
								return new JsonObject
								{
									{ "$id", signalNode["$id"]?.GetValue<int>() },
									{ "$type", "Smooth" },
									{ "Signal", sourceNode },
									{ "Size", JsonSerializer.SerializeToNode( sourceRefModel.SmoothingSize, options ) }
								};
							}

							sourceNode.Insert( 0, "$id", signalNode["$id"]?.GetValue<int>() );

							return sourceNode;
						}

					default:
						throw new NotImplementedException();
				}
			}
			catch ( Exception ex )
			{
				Log.Error( ex, "Unable to upgrade legacy source block." );
				return signalNode;
			}
		}

		foreach ( var propertyName in NestedSignalPropertyNames )
		{
			if ( signalNode[propertyName] is not JsonObject nestedSignalNode ) continue;

			signalNode[propertyName] = UpgradeLegacySources( nestedSignalNode, sourceModels, options );
		}

		return signalNode;
	}
}

file sealed class MovieProjectConverter : JsonConverter<MovieProject>
{
	public override void Write( Utf8JsonWriter writer, MovieProject value, JsonSerializerOptions options )
	{
		JsonSerializer.Serialize( writer, value.Serialize(), options );
	}

	public override MovieProject? Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		var project = new MovieProject();
		var node = JsonSerializer.Deserialize<JsonNode>( ref reader, options )!;

		project.Deserialize( node );

		return project;
	}
}

file sealed class MovieSerializationContext : IDisposable
{
	public static MovieSerializationContext Push()
	{
		return Current = new MovieSerializationContext( Current );
	}

	[field: ThreadStatic]
	public static MovieSerializationContext? Current { get; private set; }

	private readonly Dictionary<IPropertySignal, int> _signalsToId = new();
	private readonly Dictionary<int, IPropertySignal> _signalsFromId = new();

	private readonly MovieSerializationContext? _parent;

	private MovieSerializationContext( MovieSerializationContext? parent )
	{
		_parent = parent;
	}

	public void ResetSignals()
	{
		_signalsToId.Clear();
		_signalsFromId.Clear();
	}

	public bool TryRegisterSignal( IPropertySignal signal, out int id )
	{
		if ( _signalsToId.TryGetValue( signal, out id ) )
		{
			return false;
		}

		_signalsToId[signal] = id = _signalsToId.Count + 1;

		return true;
	}

	public void RegisterSignal( int id, IPropertySignal signal ) => _signalsFromId[id] = signal;
	public IPropertySignal GetSignal( int id ) => _signalsFromId[id];

	public void Dispose()
	{
		if ( Current != this ) throw new InvalidOperationException();

		Current = _parent;
	}
}

[JsonPolymorphic]
[JsonDerivedType( typeof( ProjectReferenceTrackModel ), "Reference" )]
[JsonDerivedType( typeof( ProjectPropertyTrackModel ), "Property" )]
[JsonDerivedType( typeof( ProjectSequenceTrackModel ), "Sequence" )]
[Expose]
public abstract record ProjectTrackModel( string Name, Type TargetType,
	[property: JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )] Guid? ParentId );

file sealed record ProjectReferenceTrackModel( string Name, Type TargetType, Guid? ParentId,
	[property: JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )] TrackMetadata? Metadata )
	: ProjectTrackModel( Name, TargetType, ParentId )
{
	[JsonIgnore( Condition = JsonIgnoreCondition.WhenWriting ), JsonPropertyName( "ReferenceId" )]
	public Guid? LegacyReferenceId
	{
		get => null;
		init
		{
			if ( value is null ) return;

			Metadata = new TrackMetadata( ReferenceId: value );
		}
	}
}

file enum BlockFormat
{
	Editor,
	Compiled
}

file sealed record ProjectPropertyTrackModel( string Name, Type TargetType, Guid? ParentId, BlockFormat Format = BlockFormat.Editor,
	[property: JsonPropertyOrder( 100 ), JsonIgnore( Condition = JsonIgnoreCondition.WhenWritingNull )] JsonArray? Blocks = null )
	: ProjectTrackModel( Name, TargetType, ParentId );

file sealed record ProjectSequenceTrackModel( string Name, Guid? ParentId, ImmutableArray<ProjectSequenceBlockModel> Blocks )
	: ProjectTrackModel( Name, typeof( MovieResource ), ParentId );

file sealed record ProjectSequenceBlockModel(
	MovieTimeRange TimeRange,
	MovieTransform Transform,
	MovieResource Resource );

partial interface IProjectTrack
{
	ProjectTrackModel Serialize( JsonSerializerOptions options );
	void Deserialize( ProjectTrackModel model, JsonSerializerOptions options );
}

partial class ProjectTrack<T>
{
	public abstract ProjectTrackModel Serialize( JsonSerializerOptions options );
	public abstract void Deserialize( ProjectTrackModel model, JsonSerializerOptions options );
}

partial class ProjectReferenceTrack<T>
{
	public override ProjectTrackModel Serialize( JsonSerializerOptions options )
	{
		return new ProjectReferenceTrackModel( Name, TargetType, Parent?.Id, Metadata );
	}

	public override void Deserialize( ProjectTrackModel model, JsonSerializerOptions options )
	{
		if ( model is not ProjectReferenceTrackModel refModel ) return;

		Metadata = refModel.Metadata;
	}
}

partial class ProjectPropertyTrack<T>
{
	public override ProjectTrackModel Serialize( JsonSerializerOptions options )
	{
		if ( Blocks.Count == 0 )
		{
			return new ProjectPropertyTrackModel( Name, TargetType, Parent?.Id );
		}

		MovieSerializationContext.Current?.ResetSignals();

		var model = new ProjectPropertyTrackModel( Name, TargetType, Parent?.Id );

		if ( Blocks.All( x => x.Signal is ILiteralSignal ) )
		{
			// Fast path: all blocks are literals so we can serialize in a compressed format

			return model with
			{
				Format = BlockFormat.Compiled,
				Blocks = JsonSerializer.SerializeToNode( Blocks.SelectMany( x => x.Compile() ), options )!.AsArray()
			};
		}
		else
		{
			return model with
			{
				Format = BlockFormat.Editor,
				Blocks = JsonSerializer.SerializeToNode( Blocks, options )!.AsArray()
			};
		}
	}

	public override void Deserialize( ProjectTrackModel model, JsonSerializerOptions options )
	{
		if ( model is not ProjectPropertyTrackModel propertyModel ) return;

		MovieSerializationContext.Current?.ResetSignals();

		_blocks.Clear();
		_blocksChanged = true;

		switch ( propertyModel.Format )
		{
			case BlockFormat.Editor:
				{
					if ( propertyModel.Blocks?.Deserialize<ImmutableArray<PropertyBlock<T>>>( options ) is { } blocks )
					{
						_blocks.AddRange( blocks.Select( x => x.Reduce() ) );
					}

					break;
				}

			case BlockFormat.Compiled:
				{
					if ( propertyModel.Blocks?.Deserialize<ImmutableArray<ICompiledPropertyBlock<T>>>( options ) is { } blocks )
					{
						_blocks.AddRange( blocks.Select( x => x.ToProjectBlock() ) );
					}

					break;
				}
		}
	}
}

partial class ProjectSequenceTrack
{
	public override ProjectTrackModel Serialize( JsonSerializerOptions options )
	{
		return new ProjectSequenceTrackModel( Name, Parent?.Id, [.. Blocks.Select( x => new ProjectSequenceBlockModel( x.TimeRange, x.Transform, x.Resource ) )] );
	}

	public override void Deserialize( ProjectTrackModel model, JsonSerializerOptions options )
	{
		if ( model is not ProjectSequenceTrackModel sequenceModel ) return;

		_tracksInvalid = true;

		_blocks.Clear();

		if ( sequenceModel.Blocks is { IsDefaultOrEmpty: false } blocks )
		{
			_blocks.AddRange( blocks.Select( x => new ProjectSequenceBlock( x.TimeRange, x.Transform, x.Resource ) ) );
		}
	}
}

/// <summary>
/// Stable serialized name for a property signal implementation.
/// </summary>
public sealed class JsonDiscriminatorAttribute( string value ) : Attribute
{
	/// <summary>
	/// Name written to the signal's type discriminator.
	/// </summary>
	public string Value { get; } = value;
}

[JsonConverter( typeof( PropertySignalConverter<> ) )]
partial record PropertySignal<T>;

file class PropertySignalConverter<T> : JsonConverter<PropertySignal<T>>
{
	[SkipHotload]
	private static ImmutableDictionary<string, Type>? _discriminatorLookup;

	private static string GetDiscriminator( Type type )
	{
		return type.GetCustomAttribute<JsonDiscriminatorAttribute>()?.Value ?? type.Name;
	}

	private static Type GetType( string discriminator )
	{
		_discriminatorLookup ??= typeof( PropertySignal ).Assembly.GetTypes()
			.Where( x => !x.IsAbstract && x.IsGenericTypeDefinition )
			.Select( x => (Type: x, Attribute: x.GetCustomAttribute<JsonDiscriminatorAttribute>()) )
			.Where( x => x.Attribute is not null )
			.Select( x => (Name: x.Attribute!.Value, Type: x.Type.MakeGenericType( typeof( T ) )) )
			.ToImmutableDictionary( x => x.Name, x => x.Type );

		return _discriminatorLookup[discriminator];
	}

	public override void Write( Utf8JsonWriter writer, PropertySignal<T> value, JsonSerializerOptions options )
	{
		var context = MovieSerializationContext.Current!;

		if ( !context.TryRegisterSignal( value, out var id ) )
		{
			writer.WriteNumberValue( id );
			return;
		}

		var type = value.GetType();
		var node = JsonSerializer.SerializeToNode( value, type, options )!.AsObject();

		node.Insert( 0, "$id", id );
		node.Insert( 1, "$type", GetDiscriminator( type ) );

		JsonSerializer.Serialize( writer, node, options );
	}

	public override PropertySignal<T>? Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if ( reader.TokenType == JsonTokenType.Number )
		{
			var refId = JsonSerializer.Deserialize<int>( ref reader, options );

			return (PropertySignal<T>)MovieSerializationContext.Current!.GetSignal( refId );
		}

		var node = JsonSerializer.Deserialize<JsonObject>( ref reader, options )!;
		var discriminator = node["$type"]!.GetValue<string>();
		var type = GetType( discriminator );

		var signal = (PropertySignal<T>)node.Deserialize( type, options )!;

		if ( node["$id"]?.GetValue<int>() is { } id )
		{
			// Signals can be referenced multiple times if they have an ID,
			// to avoid serializing them over and over again

			MovieSerializationContext.Current!.RegisterSignal( id, signal );
		}

		return signal;
	}
}
