namespace Sandbox.AssetCompiler.Sources.Dmx;

/// <summary>Makes a <see cref="SourceScene"/> of a DMX file: a model, animation of a skeleton, or both.</summary>
sealed class DmxReader
{
	const string Mesh = "DmeMesh", Joint = "DmeJoint", Attachment = "DmeAttachment", Model = "DmeModel";

	readonly SourceScene scene = new();
	readonly DmxElement root;
	readonly DmxElement model;
	readonly string folder;

	/// <summary>What the model's nodes are relative to: the engine's axes from the file's.</summary>
	readonly DoubleTransform space;

	readonly Dictionary<DmxElement, int> nodeOf = [];

	DmxReader( DmxFile file, string path )
	{
		root = file.Root;
		folder = Path.GetDirectoryName( path )?.Replace( '\\', '/' ) ?? "";
		model = root.Type == Model ? root : ModelIn( root, "model" ) ?? ModelIn( root, "skeleton" )
			?? throw new InvalidDataException( "It has no model or skeleton in it" );
		space = TransformOf( model ) * new DoubleTransform( default, ReadAxes( file ) );
	}

	/// <param name="path">What the file is called, which others it names are relative to.</param>
	public static SourceScene Read( byte[] data, string path )
	{
		var reader = new DmxReader( DmxFile.Read( data ), path );
		reader.AddNodes();
		reader.AddMorphs();
		DmxAnimation.Add( reader.scene, reader.root, reader.model, reader.nodeOf, reader.space );
		reader.AddOrigins();
		return reader.scene;
	}

	static DmxElement ModelIn( DmxElement element, string attribute ) => element.Element( attribute ) is { Type: Model } found ? found : null;

	public static DoubleTransform TransformOf( DmxElement dag )
	{
		if ( dag.Element( "transform" ) is not { } transform ) return DoubleTransform.Identity;
		return new( ToDouble( transform.Get<Vector3>( "position" ) ), ToDouble( transform.Get( "orientation", Rotation.Identity ) ) );
	}

	public static Double3 ToDouble( Vector3 v ) => new( v.x, v.y, v.z );

	public static DoubleRotation ToDouble( Rotation r ) => new DoubleRotation( r.x, r.y, r.z, r.w ).Normalized();

	/// <summary>
	/// Which way a file faces is an element of it since version 22. Before that only which axis is up was written, and the
	/// rest depends on the application.
	/// </summary>
	DoubleRotation ReadAxes( DmxFile file )
	{
		// Axes are numbered from 1, negative ones being the other way. Forward is the first or second of the two that aren't up
		var (up, forward) = (2, 2);
		if ( file.FormatVersion >= 22 || file.Format != "model" )
		{
			if ( model.Element( "axisSystem" ) is { } axes )
			{
				up = axes.Get( "upAxis", up );
				forward = axes.Get( "forwardParity", forward );
				if ( Math.Abs( up ) is < 1 or > 3 || Math.Abs( forward ) is < 1 or > 2 ) throw new InvalidDataException( "The axes it says it's in aren't any" );
				if ( axes.Get<int>( "coordSys" ) != 0 ) throw new InvalidDataException( "Its axes are left-handed. Export it with right-handed ones" );
			}
		}
		else if ( !model.Get( "upAxis", "" ).StartsWith( "Y", StringComparison.OrdinalIgnoreCase ) )
		{
			var isUpZ = model.Get( "upAxis", "" ).StartsWith( "Z", StringComparison.OrdinalIgnoreCase );
			var application = ExportTags( root )?.Get<string>( "app" ) ?? ExportTags( model )?.Get<string>( "app" ) ?? "";
			var isMaya = application.Equals( "maya", StringComparison.OrdinalIgnoreCase );
			if ( isUpZ ) (up, forward) = isMaya ? (3, -2) : (3, 1);
			else if ( application.Equals( "modo", StringComparison.OrdinalIgnoreCase ) ) (up, forward) = (3, 1);
		}

		var upAxis = Axis( up );
		var forwardAxis = Axis( Math.Sign( forward ) * (Math.Abs( up ), Math.Abs( forward )) switch
		{
			(1, 1 ) => 2,
			(1, 2 ) or (2, 2 ) => 3,
			(3, 2 ) => 2,
			_ => 1,
		} );
		var left = Double3.Cross( upAxis, forwardAxis );

		// Rows are what goes to X, Y and Z
		var matrix = new DoubleMatrix( new( forwardAxis.X, left.X, upAxis.X ), new( forwardAxis.Y, left.Y, upAxis.Y ), new( forwardAxis.Z, left.Z, upAxis.Z ), default );
		return matrix.Decompose().Rotation;

		static Double3 Axis( int axis ) => new( Math.Abs( axis ) == 1 ? Math.Sign( axis ) : 0, Math.Abs( axis ) == 2 ? Math.Sign( axis ) : 0, Math.Abs( axis ) == 3 ? Math.Sign( axis ) : 0 );
	}

	/// <summary>What exported it. Older exporters have prefixes of their own on the name.</summary>
	public static DmxElement ExportTags( DmxElement element ) =>
		element.Attributes.FirstOrDefault( x => x.Value is DmxElement && x.Key.Contains( "exportTags", StringComparison.OrdinalIgnoreCase ) ).Value as DmxElement;

	void AddNodes()
	{
		var meshes = new List<(DmxElement Mesh, int Node)>();
		if ( model.Element( "shape" ) is { Type: Mesh } own ) meshes.Add( (own, -1) );

		var next = new Stack<(DmxElement Dag, int Parent)>();
		Push( model, -1 );
		while ( next.TryPop( out var item ) )
		{
			var (dag, parent) = item;
			if ( !nodeOf.TryAdd( dag, scene.Nodes.Count ) ) throw new InvalidDataException( $"The node {dag.Name} is in more than one place" );

			var local = TransformOf( dag );
			var isJoint = dag.Type == Joint;
			var node = scene.Nodes.Count;
			scene.Nodes.Add( new() { Name = dag.Name, Parent = parent, Local = (parent < 0 ? space * local : local).ToTransform(), IsJoint = isJoint, IsBone = isJoint } );

			if ( dag.Element( "shape" ) is { } shape )
			{
				if ( shape.Type == Mesh ) meshes.Add( (shape, node) );
				else if ( shape.Type == Attachment ) scene.Attachments.Add( new( shape.Name, parent < 0 ? model.Name : scene.Nodes[parent].Name, local.ToTransform() ) );
			}
			Push( dag, node );
		}

		var joints = Array.ConvertAll( model.Array<DmxElement>( "jointList" ), x => x?.Type == Joint ? nodeOf.GetValueOrDefault( x, -1 ) : -1 );
		var built = new SourceMesh[meshes.Count];
		Parallel.For( 0, built.Length, i => built[i] = new DmxMeshBuilder( meshes[i].Mesh, joints ).Build( meshes[i].Node, meshes[i].Node < 0 ? space : DoubleTransform.Identity, scene ) );
		scene.Meshes.AddRange( built.Where( x => x is not null ) );

		void Push( DmxElement dag, int node )
		{
			foreach ( var child in dag.Elements( "children" ).Reverse() ) next.Push( (child, node) );
		}
	}

	void AddMorphs()
	{
		if ( (root.Element( "combinationOperator" ) ?? model.Element( "combinationOperator" )) is not { } combination ) return;

		foreach ( var control in combination.Elements( "controls" ) )
		{
			if ( FindControl( control.Name ) ) continue;
			scene.MorphControls.Add( new( control.Name, control.Get<bool>( "stereo" ), control.Get( "flexMin", 0f ), control.Get( "flexMax", 1f ) ) );
		}

		var targets = new List<string>();
		foreach ( var target in combination.Elements( "targets" ) )
		{
			var hasRules = target.Type == "DmeFlexRules";
			var mesh = hasRules ? target.Element( "target" ) : target;
			if ( mesh?.Type == Mesh ) targets.AddRange( mesh.Elements( "deltaStates" ).Select( x => x.Name ) );
			if ( !hasRules ) continue;

			foreach ( var rule in target.Elements( "deltaStates" ) )
			{
				if ( rule.Type == "DmeFlexRulePassThrough" ) scene.MorphRules.Add( new( rule.Name, rule.Name ) );
				else if ( rule.Type == "DmeFlexRuleExpression" ) scene.MorphRules.Add( new( rule.Name, rule.Get( "expr", "" ) ) );
				else scene.Warnings.Add( $"The morph rule {rule.Name} is of a kind that isn't known: {rule.Type}" );
			}
		}

		foreach ( var target in targets )
		{
			if ( !FindControl( target ) && !scene.MorphRules.Exists( x => Same( x.Target, target ) ) ) scene.MorphControls.Add( new( target ) );
		}

		bool FindControl( string name ) => scene.MorphControls.Exists( x => Same( x.Name, name ) );
		static bool Same( string a, string b ) => string.Equals( a, b, StringComparison.OrdinalIgnoreCase );
	}

	void AddOrigins()
	{
		foreach ( var source in root.Element( "makefile" )?.Elements( "sources" ) ?? [] )
		{
			var path = source.Name.Replace( '\\', '/' );
			if ( path.Length > 0 ) scene.ExportedFrom.Add( Path.IsPathRooted( path ) ? path : SourcePath.Join( folder, path ) );
		}
	}
}
