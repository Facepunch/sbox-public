namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>Something in an FBX file that connections refer to: a node, its geometry, a material, an animation curve.</summary>
sealed class FbxObject
{
	/// <summary>"Model", "Geometry", "Deformer" and so on.</summary>
	public string Class { get; init; }

	/// <summary>Which sort of that, such as "LimbNode" or "Skin".</summary>
	public string Kind { get; init; }

	public string Name { get; init; }

	public FbxNode Node { get; init; }

	public FbxProperties Properties { get; init; }

	/// <summary>What's connected to it, in the file's order, and the property of it they're connected to, or null.</summary>
	public List<(FbxObject Object, string Property)> Sources { get; } = [];

	/// <summary>What it's connected to.</summary>
	public List<(FbxObject Object, string Property)> Targets { get; } = [];

	public bool Is( string type ) => Class == type;

	public bool Is( string type, string kind ) => Class == type && Kind == kind;

	/// <summary>The objects of a class that are part of this, rather than something that drives one of its properties.</summary>
	public IEnumerable<FbxObject> Parts( string type, string kind = null )
	{
		foreach ( var (source, property) in Sources )
		{
			if ( property is null && source.Class == type && (kind is null || source.Kind == kind) ) yield return source;
		}
	}

	public override string ToString() => $"{Class}.{Kind} {Name}";
}

/// <summary>What an object has set, over what the file says every object of its class has unless it's set.</summary>
/// <param name="FirstValue">How many things are before a property's values.</param>
readonly record struct FbxProperties( FbxNode Own, FbxNode Defaults, int FirstValue )
{
	FbxNode Find( string name ) => FindIn( Own, name ) ?? FindIn( Defaults, name );

	static FbxNode FindIn( FbxNode properties, string name )
	{
		if ( properties is null ) return null;

		// The last one counts when there are several
		for ( var i = properties.Children.Count - 1; i >= 0; i-- )
		{
			if ( properties.Children[i].Text( 0 ) == name ) return properties.Children[i];
		}
		return null;
	}

	public bool Has( string name ) => Find( name ) is { } property && property.Values.Length > FirstValue;

	public double Number( string name, double fallback = 0 ) => Find( name )?.Number( FirstValue, fallback ) ?? fallback;

	public long Integer( string name, long fallback = 0 ) => Find( name )?.Integer( FirstValue, fallback ) ?? fallback;

	public string Text( string name ) => Find( name )?.Text( FirstValue );

	public Double3 Vector( string name, Double3 fallback = default )
	{
		var property = Find( name );
		return property is null || property.Values.Length <= FirstValue ? fallback
			: new( property.Number( FirstValue ), property.Number( FirstValue + 1 ), property.Number( FirstValue + 2 ) );
	}

	/// <summary>Attributes the artist added, as text.</summary>
	public IEnumerable<(string Name, string Value)> Custom()
	{
		if ( Own is null ) yield break;

		foreach ( var property in Own.Children )
		{
			// "U" is for user
			if ( property.Text( FirstValue - 1 )?.Contains( 'U' ) != true || property.Values.Length <= FirstValue ) continue;
			var values = property.Values[FirstValue..].Select( x => x.Data as string ?? x.Number.ToString( System.Globalization.CultureInfo.InvariantCulture ) );
			yield return (property.Text( 0 ) ?? "", string.Join( " ", values ));
		}
	}
}

/// <summary>A document's objects and how they're connected.</summary>
sealed class FbxObjects
{
	readonly Dictionary<long, FbxObject> byId = [];
	readonly Dictionary<string, long> namedIds = new( StringComparer.Ordinal );
	readonly Dictionary<string, List<(string Kind, FbxNode Properties)>> templates = new( StringComparer.Ordinal );
	readonly FbxDocument document;

	/// <summary>What nodes without a parent are connected to.</summary>
	public FbxObject Root { get; } = new() { Class = "Model", Kind = "", Name = "" };

	/// <summary>In the file's order.</summary>
	public List<FbxObject> All { get; } = [];

	public FbxProperties Settings { get; private set; }

	public FbxProperties SceneInfo { get; private set; }

	/// <summary>What times are counted in.</summary>
	public double TicksPerSecond { get; }

	public FbxObjects( FbxDocument document )
	{
		this.document = document;
		TicksPerSecond = ReadTicks();
		ReadTemplates();

		var file = document.Root;
		SceneInfo = PropertiesOf( file.Find( "FBXHeaderExtension" )?.Find( "SceneInfo" ), null );
		Settings = PropertiesOf( file.Find( "GlobalSettings" ), null );

		byId[0] = Root;
		if ( document.Version >= 7000 )
		{
			if ( file.Find( "Documents" )?.Find( "Document" )?.Find( "RootNode" ) is { } root ) byId[IdOf( root, 0 )] = Root;
		}
		else
		{
			byId[Named( document.IsText ? "Model::Scene" : "Scene\0\u0001Model" )] = Root;
		}

		foreach ( var section in file.FindAll( "Objects" ) )
		{
			foreach ( var node in section.Children ) Add( node );
		}
		foreach ( var section in file.FindAll( "Connections" ) )
		{
			foreach ( var node in section.Children ) Connect( node );
		}
	}

	/// <summary>Finer since 8.0, or when the header says so.</summary>
	double ReadTicks()
	{
		const double ticks = 46186158000, fineTicks = 141120000;

		var header = document.Root.Find( "FBXHeaderExtension" );
		if ( document.Version >= 8000 ) return fineTicks;
		if ( (header?.Find( "FBXHeaderVersion" )?.Integer( 0 ) ?? 0) < 1004 ) return ticks;

		var definition = header.Find( "OtherFlags" )?.Find( "TCDefinition" );
		return definition is not null && definition.Integer( 0 ) != 127 ? fineTicks : ticks;
	}

	void ReadTemplates()
	{
		foreach ( var type in document.Root.Find( "Definitions" )?.FindAll( "ObjectType" ) ?? [] )
		{
			var list = new List<(string, FbxNode)>();
			foreach ( var template in type.FindAll( "PropertyTemplate" ) )
			{
				if ( PropertiesOf( template, null ).Own is { } properties ) list.Add( (WithoutPrefix( template.Text( 0 ) ?? "" ), properties) );
			}
			if ( type.Text( 0 ) is { } name ) templates[name] = list;
		}
	}

	FbxNode TemplateOf( string type, string kind )
	{
		if ( !templates.TryGetValue( type, out var list ) ) return null;

		// These have one for every kind, whatever it's called
		var isShared = type is "Material" or "Model" or "AnimationStack" or "AnimationLayer";
		foreach ( var (name, properties) in list )
		{
			if ( isShared || name == kind ) return properties;
		}
		return null;
	}

	static string WithoutPrefix( string kind ) => kind.Length > 3 && kind.StartsWith( "Fbx", StringComparison.Ordinal ) ? kind[3..] : kind;

	static FbxProperties PropertiesOf( FbxNode node, FbxNode template )
	{
		if ( node?.Find( "Properties70" ) is { } current ) return new( current, template, 4 );
		if ( node?.Find( "Properties60" ) is { } old ) return new( old, template, 3 );
		return new( null, template, 4 );
	}

	/// <summary>Before 7.0 objects are referred to by name. Those get numbers no file has.</summary>
	long Named( string name )
	{
		if ( !namedIds.TryGetValue( name, out var id ) ) namedIds[name] = id = long.MinValue + namedIds.Count;
		return id;
	}

	public long IdOf( FbxNode node, int index ) => node.Text( index ) is { } name ? Named( name ) : node.Integer( index );

	public FbxObject Find( long id ) => byId.GetValueOrDefault( id );

	void Add( FbxNode node )
	{
		var hasIds = document.Version >= 7000;
		if ( node.Name == "GlobalSettings" )
		{
			Settings = PropertiesOf( node, null );
			return;
		}
		if ( node.Name == "SceneInfo" )
		{
			SceneInfo = PropertiesOf( node, null );
			return;
		}
		if ( node.Text( hasIds ? 1 : 0 ) is not { } full || node.Text( hasIds ? 2 : 1 ) is not { } kind ) return;

		kind = WithoutPrefix( kind );
		var added = new FbxObject
		{
			Class = node.Name,
			Kind = kind,
			Name = NameIn( full ),
			Node = node,
			Properties = PropertiesOf( node, TemplateOf( node.Name, kind ) ),
		};
		All.Add( added );
		byId.TryAdd( IdOf( node, 0 ), added );

		// Older nodes have what they're for in them rather than connected to them
		if ( !hasIds && node.Name == "Model" ) AddAttribute( added );
		if ( document.Version <= 7100 && (node.Name == "Geometry" || !hasIds) ) AddOldShapes( hasIds ? added : added.Sources.FirstOrDefault().Object );
	}

	/// <summary>Names have their class with them: after one in a binary file and before it in a text one.</summary>
	string NameIn( string full )
	{
		var split = full.IndexOf( document.IsText ? "::" : "\0\u0001", StringComparison.Ordinal );
		if ( split < 0 ) return full;
		return document.IsText ? full[(split + 2)..] : full[..split];
	}

	void AddAttribute( FbxObject model )
	{
		var isMesh = model.Kind == "Mesh" || (model.Kind == "" && model.Node.Find( "Vertices" ) is not null && model.Node.Find( "PolygonVertexIndex" ) is not null);
		if ( !isMesh && model.Kind is "" or "Model" ) return;

		var attribute = new FbxObject { Class = isMesh ? "Geometry" : "NodeAttribute", Kind = isMesh ? "Mesh" : model.Kind, Name = model.Name, Node = model.Node, Properties = model.Properties };
		All.Add( attribute );
		Connect( attribute, model, null );
	}

	/// <summary>Up to 7.1 a mesh's morph targets are in it, and how far each is on is a property of the mesh with its name.</summary>
	void AddOldShapes( FbxObject mesh )
	{
		if ( mesh?.Is( "Geometry", "Mesh" ) != true ) return;

		FbxObject deformer = null;
		foreach ( var node in mesh.Node.FindAll( "Shape" ) )
		{
			if ( node.Text( 0 ) is not { } name ) continue;
			if ( deformer is null )
			{
				deformer = new() { Class = "Deformer", Kind = "BlendShape", Name = name, Node = node };
				Connect( deformer, mesh, null );
			}
			var channel = new FbxObject { Class = "Deformer", Kind = "BlendShapeChannel", Name = name, Node = node };
			var shape = new FbxObject { Class = "Geometry", Kind = "Shape", Name = name, Node = node };
			Connect( channel, deformer, null );
			Connect( shape, channel, null );
		}
	}

	static void Connect( FbxObject source, FbxObject target, string property )
	{
		target.Sources.Add( (source, property) );
		source.Targets.Add( (target, property) );
	}

	void Connect( FbxNode node )
	{
		var type = node.Text( 0 );
		if ( type is not ("OO" or "OP") || node.Values.Length < 3 ) return;
		if ( Find( IdOf( node, 1 ) ) is not { } source || Find( IdOf( node, 2 ) ) is not { } target ) return;

		// Some exporters connect everything to the root
		if ( target == Root && source.Class != "Model" ) return;

		var property = type == "OP" ? node.Text( 3 ) : null;
		if ( document.Version < 7000 && property is null && source.Class == "Deformer" && target.Class == "Model" )
		{
			target = target.Sources.FirstOrDefault( x => x.Object.Class == "Geometry" ).Object ?? target;
		}
		Connect( source, target, string.IsNullOrEmpty( property ) ? null : property );
	}
}
