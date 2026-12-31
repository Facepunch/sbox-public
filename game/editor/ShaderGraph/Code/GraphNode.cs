using System;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

/// <summary>A node retains its identity across canvas rebuilds, removal and undo.
/// The import preserves unknown asset fields. Typed changes are applied on save or copy.</summary>
internal sealed partial class GraphNode
{
	public string Id { get; }
	public string Kind { get; }
	// Copies keep a common member identity but own distinct sockets in the flat graph.
	internal string SharedId => sharedId ?? Id;
	private string sharedId;
	// Two instances of the same group can be distinct members of a larger group.
	internal string GroupSource => groupSource ?? SharedId;
	internal bool IsInstanceOf( GraphNode group ) => Kind == GraphDocument.GroupType && GroupSource == group.GroupSource;
	private string groupSource;
	internal string ParameterSource { get; private set; }

	// Old graphs can contain arbitrary extension fields, including a port named ParameterSource.
	internal static string ReadParameterSource( JsonObject asset ) =>
		asset["ParameterSource"] is JsonValue source && source.TryGetValue<string>( out var id ) &&
		asset["_class"] is JsonValue kind && kind.TryGetValue<string>( out var name ) &&
		NodeCatalog.Find( name )?.ReferenceKind != null ? id : null;

	internal void BindSource( string id )
	{
		ParameterSource = id;
		data["ParameterSource"] = id;
	}
	internal long DependencyVisit { get; set; }
	internal long SnapshotRevision
	{
		get;
		set
		{
			field = value;
			InvalidateAsset();
		}
	}
	// Only editable nodes own asset data. Compiler snapshots carry resolved values.
	private readonly JsonObject data;
	private Vector2? position;
	private float[] components;
	private bool valueDirty;

	internal ReadOnlySpan<float> Constant( int width )
	{
		if ( components?.Length != width )
		{
			if ( defaults?.Error is {} error ) throw new GraphCompileException( error );
			var decoded = new float[width];
			GraphNumbers.ReadConstant( Id, data["Value"], decoded );
			if ( IsIntegerConstant && !ShaderInput.ValidIntegers( decoded ) )
				throw GraphCompileException.At( Id, "Value", "Supply whole numbers for an integer parameter." );
			components = decoded;
		}
		return components;
	}

	internal bool MatchesConstant( ReadOnlySpan<float> values )
	{
		try { return GraphNumbers.SameBits( Constant( values.Length ), values ); }
		catch ( GraphCompileException ) { return false; } // A valid edit repairs a malformed imported constant.
	}

	// Each gesture owns a new buffer. Published snapshots and history share the previous one.
	internal readonly record struct SavedValue( float[] Components, RampValue Ramp, bool Dirty );

	internal SavedValue CaptureValue() => new( components, ramp, valueDirty );

	internal void RestoreValue( SavedValue saved ) =>
		(components, ramp, valueDirty) = (saved.Components, saved.Ramp, saved.Dirty);

	internal void SetConstant( float[] values ) => (components, valueDirty) = (values, true);

	public JsonObject Data => data;

	private GraphNode( string id, string kind, JsonObject data = null ) => (Id, Kind, this.data) = (id, kind, data);

	public static GraphNode Read( JsonObject data )
	{
		if ( (string)data["_class"] == "TextureCoord" && ReadFlag( data["UseSecondaryCoord"] ) is {} secondary )
		{
			data["Channel"] ??= secondary ? "UV2" : "UV0";
			data.Remove( "UseSecondaryCoord" );
		}

		var group = data["GroupId"] is JsonValue field && field.TryGetValue<string>( out var id ) ? id : null;
		return new( GraphDocument.Required( data, "Identifier" ), (string)data["_class"], data )
		{
			sharedId = FunctionFields.Text( data["SharedId"] ),
			groupSource = FunctionFields.Text( data["GroupSource"] ),
			ParameterSource = ReadParameterSource( data ),
			GroupId = group,
			importedGroup = group,
			fieldEdits = data[WireLayoutField] is JsonObject { Count: > 0 } offsets ? new() { [WireLayoutField] = new WireLayout( offsets ) } : null
		};
	}

	private string importedGroup;
	internal string GroupId { get; set; }
	internal bool GroupEdited => GroupId != importedGroup;

	// The imported field stays untouched, including a missing, null or malformed coordinate.
	internal bool HasPosition => PositionEdited || data["Position"] != null;
	internal bool PositionEdited { get; private set; }
	internal Vector2 Position
	{
		get => position ??= GraphLayout.PositionOf( data );
		set => SetPosition( value, edited: true );
	}

	internal void SetPosition( Vector2 value, bool edited )
	{
		position = value;
		PositionEdited = edited;
		encodedPosition = null;
	}

	internal Vector2 CommentSize => annotation?.Current.Size ?? GraphLayout.SizeOf( data );

	public bool IsOutput => Kind is "Result" or "FunctionResult";

	internal string RequireKind() => Kind ?? throw new System.IO.InvalidDataException( "Missing _class." );

	// Only for captured nodes. Fields and buffers are frozen, but lazy lookups belong to each compiler.
	internal GraphNode CopyForCompiler() => (GraphNode)MemberwiseClone();

	/// <summary>
	/// Committed numeric buffers and wire endpoints are immutable. Only an active
	/// edit can still be writing to a buffer when the preview worker starts.
	/// </summary>
	internal GraphNode Snapshot( bool editing )
	{
		// Result declarations and wires contain all the shader state of a function result.
		// Both are immutable for the lifetime of this preview, even if the editor rewires a port.
		if ( Kind == "FunctionResult" )
			return new( Id, Kind )
			{
				inputs = CaptureInputs(),
				returns = Returns,
				functionSockets = functionSockets,
				previewChannels = previewChannels,
				SnapshotRevision = SnapshotRevision
			};

		var definition = Kind != null ? FunctionGraph.Describe( this, Kind ) : null;
		if ( definition?.HasImage == true ) return CaptureTexture( definition.Choices );

		bool call = Kind == "SubgraphNode";
		bool parameter = definition?.IsParameter == true;
		var metadata = parameter || Kind == "SubgraphInput" ? CaptureParameter( definition.ConstantWidth ) : null;
		if ( Kind == "ColorRamp" ) ramp ??= ReadImportedRamp();
		if ( call ) CaptureArguments();
		else if ( definition != null )
		{
			importedInputs ??= ReadImportedInputs( definition );
			if ( definition.Choices.Length != 0 || definition.Toggle != null )
				previewOptions ??= CaptureOptions( definition );
		}

		return new( Id, Kind )
		{
			inputs = CaptureInputs(),
			ParameterSource = ParameterSource,
			bypass = Bypass,
			custom = custom,
			multiSwitch = multiSwitch,
			sharedId = sharedId,
			defaults = metadata,
			components = editing ? (float[])components?.Clone() : components,
			ramp = ramp,
			overrides = CaptureOverrides( editing ),
			importedInputs = importedInputs == noDefaults ? null : importedInputs,
			styleEdit = styleEdit == null ? null : new() { Value = Style },
			binding = parameter ? Parameter : binding,
			parameterKey = parameterKey,
			SnapshotRevision = SnapshotRevision,
			functionPath = call ? FunctionPath : null,
			caption = call ? (true, CustomTitle) : default,
			invalidOverrides = call && OverrideError != null,
			declaration = declaration,
			argument = argument,
			functionSockets = functionSockets,
			previewOptions = previewOptions
		};
	}

	public static GraphNode Create( string kind )
	{
		var id = Guid.NewGuid().ToString( "N" );
		return new( id, kind, new JsonObject { ["_class"] = kind, ["Identifier"] = id } );
	}
}
