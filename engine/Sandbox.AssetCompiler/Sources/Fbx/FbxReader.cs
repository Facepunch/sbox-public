using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>Makes a <see cref="SourceScene"/> of an FBX file.</summary>
sealed class FbxReader
{
	readonly SourceScene scene = new();
	readonly string folder;
	readonly FbxObjects objects;

	/// <summary>Every node, each followed by everything under it.</summary>
	readonly List<FbxModel> models = [];

	readonly Dictionary<FbxObject, FbxModel> modelOf = [];

	/// <summary>Turns the file's axes to the engine's.</summary>
	readonly DoubleMatrix axes;

	/// <summary>Where each bone was when something was skinned to it.</summary>
	readonly Dictionary<FbxModel, List<DoubleMatrix>> binds = [];

	readonly List<Dictionary<FbxModel, DoubleMatrix>> bindPoses = [];

	/// <summary>What's left of a node's transform when only its position and rotation are kept, which its mesh gets.</summary>
	readonly Dictionary<FbxModel, DoubleMatrix> leftOver = [];

	readonly Dictionary<FbxModel, DoubleMatrix> rigidWorlds = [];

	FbxReader( FbxDocument document, string path )
	{
		folder = Path.GetDirectoryName( path )?.Replace( '\\', '/' ) ?? "";
		objects = new( document );
		axes = ReadAxes( objects.Settings );
	}

	/// <param name="path">What the file is called, which textures in it are relative to.</param>
	public static SourceScene Read( byte[] data, string path )
	{
		var document = FbxDocument.Read( data );
		if ( document.Version < 6000 ) throw new InvalidDataException( $"FBX {document.Version / 1000}.{document.Version / 100 % 10} files are too old to read. Export it as FBX 7.4 or later" );

		var reader = new FbxReader( document, path );
		reader.BuildHierarchy();
		reader.ReadBinds();
		reader.AddNodes();
		reader.AddMeshes();
		new FbxAnimation( reader.scene, document, reader.objects, reader.models, reader.axes ).AddAll();
		reader.AddOrigins();
		return reader.scene;
	}

	/// <summary>Which way a file faces is a setting of it. Maya's, Y up and Z forward, is what it's taken for without one.</summary>
	static DoubleMatrix ReadAxes( FbxProperties settings )
	{
		var up = Axis( "UpAxis", 1 );
		var front = Axis( "FrontAxis", 2 );
		var side = Axis( "CoordAxis", 0 );
		if ( Math.Abs( Double3.Dot( up, Double3.Cross( front, side ) ) ) != 1 ) (up, front, side) = (new( 0, 1, 0 ), new( 0, 0, 1 ), new( 1, 0, 0 ));

		// Rows are what goes to X, Y and Z
		return new( new( front.X, side.X, up.X ), new( front.Y, side.Y, up.Y ), new( front.Z, side.Z, up.Z ), default );

		Double3 Axis( string name, int fallback )
		{
			var axis = settings.Integer( name, fallback );
			var sign = settings.Integer( $"{name}Sign", 1 ) > 0 ? 1 : -1;
			return new( axis == 0 ? sign : 0, axis == 1 ? sign : 0, axis == 2 ? sign : 0 );
		}
	}

	void BuildHierarchy()
	{
		var root = new FbxModel( objects.Root );
		modelOf[objects.Root] = root;
		foreach ( var item in objects.All )
		{
			if ( item.Is( "Model" ) ) modelOf[item] = new( item );
		}
		foreach ( var item in objects.All )
		{
			if ( !item.Is( "Model" ) ) continue;

			var model = modelOf[item];
			var parent = item.Targets.LastOrDefault( x => x.Property is null && x.Object.Is( "Model" ) ).Object;
			model.Parent = parent is null ? root : modelOf[parent];
			model.Parent.Children.Add( model );
		}

		var next = new Stack<FbxModel>( Enumerable.Reverse( root.Children ) );
		while ( next.TryPop( out var model ) )
		{
			models.Add( model );
			for ( var i = model.Children.Count - 1; i >= 0; i-- ) next.Push( model.Children[i] );
		}
		if ( models.Count != modelOf.Count - 1 ) throw new InvalidDataException( "It has nodes that are under themselves" );
	}

	FbxModel ModelOf( FbxObject item ) => item is null ? null : modelOf.GetValueOrDefault( item );

	static FbxObject BoneOf( FbxObject cluster ) => cluster.Parts( "Model" ).FirstOrDefault();

	void ReadBinds()
	{
		foreach ( var item in objects.All )
		{
			if ( item.Is( "Deformer", "Cluster" ) && ModelOf( BoneOf( item ) ) is { } bone )
			{
				if ( !binds.TryGetValue( bone, out var list ) ) binds[bone] = list = [];
				if ( item.Node.Find( "Transform" ) is not null && item.Node.ChildNumbers<double>( "TransformLink" ) is { Length: >= 16 } matrix ) list.Add( axes * DoubleMatrix.From( matrix ) );
			}
			else if ( item.Is( "Pose", "BindPose" ) )
			{
				var pose = new Dictionary<FbxModel, DoubleMatrix>();
				foreach ( var node in item.Node.FindAll( "PoseNode" ) )
				{
					if ( node.Find( "Node" ) is not { } id || node.ChildNumbers<double>( "Matrix" ) is not { Length: >= 16 } matrix ) continue;
					if ( ModelOf( objects.Find( objects.IdOf( id, 0 ) ) ) is { } model ) pose.TryAdd( model, axes * DoubleMatrix.From( matrix ) );
				}
				bindPoses.Add( pose );
			}
		}
	}

	/// <summary>
	/// Where a node was when things were skinned, by the first bind pose that agrees with everything skinned to it. Files can
	/// have several, and some of those are left over from before the skeleton changed.
	/// </summary>
	DoubleMatrix? BindPoseOf( FbxModel model )
	{
		var clusters = binds.GetValueOrDefault( model );
		foreach ( var pose in bindPoses )
		{
			if ( pose.TryGetValue( model, out var world ) && (clusters is null || clusters.TrueForAll( x => IsSame( world, x ) )) ) return world;
		}
		return null;

		static bool IsSame( in DoubleMatrix a, in DoubleMatrix b ) => IsNear( a.X, b.X, 0.01 ) && IsNear( a.Y, b.Y, 0.01 ) && IsNear( a.Z, b.Z, 0.01 )
			&& IsNear( a.Origin, b.Origin, 0.01 + 0.001 * b.Origin.Length );

		static bool IsNear( Double3 a, Double3 b, double most ) => Math.Abs( a.X - b.X ) <= most && Math.Abs( a.Y - b.Y ) <= most && Math.Abs( a.Z - b.Z ) <= most;
	}

	void AddNodes()
	{
		var places = new Dictionary<FbxModel, FbxModel.Placement> { [modelOf[objects.Root]] = new( axes, Double3.One, Double3.One ) };
		foreach ( var model in models )
		{
			var isTop = model.Parent.Parent is null;
			var place = places[model] = model.Place( model.Rest, places[model.Parent], isTop );
			if ( !model.IsMesh && !model.IsBone && !model.IsEmpty ) continue;

			var parent = model.Parent;
			while ( parent is not null && parent.Index < 0 ) parent = parent.Parent;

			var world = BindPoseOf( model ) ?? place.Matrix;
			var rigid = rigidWorlds[model] = world.Rigid;
			leftOver[model] = rigid.RigidInverse * world;

			model.Index = scene.Nodes.Count;
			var node = new SourceNode
			{
				Name = CleanName( model.Object.Name ),
				Parent = parent?.Index ?? -1,
				Local = (parent is null ? rigid : rigidWorlds[parent].RigidInverse * rigid).ToTransform(),
				IsJoint = model.IsBone || (model.IsEmpty && binds.ContainsKey( model )),
				IsBone = model.IsBone,
			};
			foreach ( var (name, value) in model.Object.Properties.Custom() ) node.Properties[name] = value;
			scene.Nodes.Add( node );
		}
	}

	/// <summary>A name without the namespaces that come from a scene being referenced in another.</summary>
	static string CleanName( string name )
	{
		var colon = name.LastIndexOf( ':' );
		return colon >= 0 && colon + 1 < name.Length ? name[(colon + 1)..] : name;
	}

	/// <summary>The part of a morph target's name that's its own, as "blendShape1.smile" is what Maya calls them.</summary>
	public static string MorphName( string name )
	{
		var dot = name.LastIndexOf( '.' );
		var own = CleanName( dot >= 0 && dot + 1 < name.Length ? name[(dot + 1)..] : name );
		var letters = own.Select( x => char.IsAsciiLetterOrDigit( x ) || x is '_' or '-' ? x : '_' ).ToArray();
		if ( letters.Length > 0 && char.IsAsciiDigit( letters[0] ) ) letters[0] = '_';
		return new( letters );
	}

	void AddMeshes()
	{
		var withMeshes = models.Where( x => x.IsMesh ).ToArray();
		var geometries = withMeshes.Select( x => x.Attribute ).Distinct().ToDictionary( x => x, x => new FbxGeometry() );
		Parallel.ForEach( geometries.Keys.ToArray(), mesh =>
		{
			var geometry = FbxGeometry.Read( mesh.Node );
			geometry.MakeNormals();
			lock ( geometries ) geometries[mesh] = geometry;
		} );

		var meshes = new SourceMesh[withMeshes.Length];
		Parallel.For( 0, meshes.Length, i => meshes[i] = new FbxMeshBuilder( withMeshes[i], geometries[withMeshes[i].Attribute], leftOver[withMeshes[i]] * withMeshes[i].Geometric, leftOver[withMeshes[i]].Determinant < 0 ).Build( this ) );
		foreach ( var mesh in meshes )
		{
			if ( mesh is null ) continue;

			scene.Meshes.Add( mesh );
			foreach ( var shape in mesh.Shapes )
			{
				if ( !scene.MorphControls.Exists( x => string.Equals( x.Name, shape.Name, StringComparison.OrdinalIgnoreCase ) ) ) scene.MorphControls.Add( new( shape.Name ) );
			}
		}
	}

	public string NameOf( FbxModel model )
	{
		var name = CleanName( model.Object.Name );
		if ( name.Length == 0 ) name = CleanName( model.Attribute.Name );
		return name.Length == 0 ? "unnamed_mesh" : name;
	}

	public void AddMaterials( FbxModel model, SourceMesh mesh )
	{
		var materials = model.Object.Parts( "Material" ).ToList();

		// Some exporters connect them to the mesh rather than the node
		materials.AddRange( model.Attribute.Parts( "Material" ).Skip( materials.Count ) );
		foreach ( var material in materials )
		{
			var path = material.Properties.Text( "vmatPath" ) is { Length: > 0 } given ? given : material.Properties.Text( "FBX_vmatPath" );
			var added = new SourceMaterial { Name = material.Name, Path = string.IsNullOrEmpty( path ) ? null : path.Replace( '\\', '/' ) };
			foreach ( var (source, property) in material.Sources )
			{
				if ( property is "DiffuseColor" or "Diffuse" ) AddTextures( source, added );
			}

			// Before 7.0 textures are connected to the node
			foreach ( var texture in model.Object.Parts( "Texture" ) ) AddTextures( texture, added );
			mesh.Materials.Add( added );
		}
		if ( materials.Count > 0 ) return;

		mesh.Materials.Add( new() { Name = mesh.Name, Path = FixMaterial( mesh.Name ) ?? FixMaterial( $"{mesh.Name}.vmat" ) } );

		static string FixMaterial( string name )
		{
			try
			{
				return ResourceNames.Fix( name, "vmat" );
			}
			catch ( ArgumentException )
			{
				return null;
			}
		}
	}

	void AddTextures( FbxObject texture, SourceMaterial material )
	{
		if ( texture.Is( "LayeredTexture" ) )
		{
			foreach ( var layer in texture.Parts( "Texture" ) ) AddTextures( layer, material );
			return;
		}
		if ( !texture.Is( "Texture" ) ) return;

		if ( texture.Node.ChildText( "RelativeFilename" ) is { Length: > 0 } relative && !relative.Contains( ':' ) ) material.Textures.Add( SourcePath.Join( folder, relative ) );
		if ( texture.Node.ChildText( "FileName" ) is { Length: > 0 } full ) material.Textures.Add( full.Replace( '\\', '/' ) );
	}

	public SourceSkin SkinOf( FbxModel model, int vertexCount )
	{
		const float least = 1e-4f;

		if ( model.Attribute.Parts( "Deformer", "Skin" ).FirstOrDefault() is not { } deformer ) return null;

		var influences = new List<(int Vertex, int Node, float Weight)>();
		foreach ( var cluster in deformer.Parts( "Deformer", "Cluster" ) )
		{
			if ( ModelOf( BoneOf( cluster ) ) is not { Index: >= 0 } bone || !scene.Nodes[bone.Index].IsJoint ) continue;

			var vertices = cluster.Node.ChildNumbers<int>( "Indexes" ) ?? [];
			var weights = cluster.Node.ChildNumbers<double>( "Weights" ) ?? [];
			if ( vertices.Length != weights.Length ) throw new InvalidDataException( $"The weights of {bone.Object.Name} are damaged" );
			for ( var i = 0; i < vertices.Length; i++ )
			{
				if ( (uint)vertices[i] < (uint)vertexCount && (float)weights[i] >= least ) influences.Add( (vertices[i], bone.Index, (float)weights[i]) );
			}
		}

		var starts = new int[vertexCount + 1];
		foreach ( var influence in influences ) starts[influence.Vertex + 1]++;
		for ( var i = 0; i < vertexCount; i++ ) starts[i + 1] += starts[i];
		var filled = starts[..^1];
		var sorted = new (int Node, float Weight)[influences.Count];
		foreach ( var (vertex, node, weight) in influences ) sorted[filled[vertex]++] = (node, weight);

		var skin = new SkinBuilder();
		for ( var vertex = 0; vertex < vertexCount; vertex++ )
		{
			foreach ( var (node, weight) in sorted.AsSpan( starts[vertex]..starts[vertex + 1] ) ) skin.Add( node, weight );
			skin.EndVertex();
		}
		return skin.ToSkin();
	}

	void AddOrigins()
	{
		var info = objects.SceneInfo;
		if ( info.Text( "Original|FileName" ) is { Length: > 0 } file && file != info.Text( "DocumentUrl" ) ) scene.ExportedFrom.Add( file.Replace( '\\', '/' ) );
		if ( info.Text( "Original|ApplicationNativeFile" ) is { Length: > 0 } native && !scene.ExportedFrom.Contains( native.Replace( '\\', '/' ) ) ) scene.ExportedFrom.Add( native.Replace( '\\', '/' ) );
	}
}
