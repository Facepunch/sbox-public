namespace Editor.ShaderGraph;

public enum DirectionSpace
{
	[Icon( "grid_on" ), Description( "Follow the mesh UV axes and surface normal." )] Tangent,
	[Icon( "view_in_ar" ), Description( "Use the model's local axes." )] Object,
	[Icon( "public" ), Description( "Use the scene axes, independent of the model's rotation." )] World
}

public enum NormalOutputSpace
{
	[Icon( "grid_on" ), Description( "Connect this normal to the Normal socket on Surface Output." )] Tangent,
	[Icon( "public" ), Description( "Use the scene axes for effects such as slope masks." )] World
}

internal sealed partial class SurfaceCompiler
{
	private static readonly ShaderChoice NormalFrom = new ShaderChoice<DirectionSpace>( "InputSpace" )
		{ Description = "Choose the coordinate system of the incoming normal." };
	private static readonly ShaderChoice NormalTo = new ShaderChoice<NormalOutputSpace>( "OutputSpace" )
		{ Description = "Choose the coordinate system for the converted normal." };
	internal static readonly ShaderToggle Decode = new( "DecodeNormal", true )
		{ Description = "Unpack a sampled normal map. Turn off for a vector that already represents a direction." };
	internal static readonly NodeDefinition TransformNormalNode = new( "TransformNormal", ["Input"], ["Result"],
		(c, n, _) => c.TransformNormal( n ), InputWidth: 3, ResultWidth: 3, Category: "Transform", Toggle: Decode )
		{ Domain = NodeDomain.Surface, Choices = [NormalFrom, NormalTo], Description = "Convert a normal to tangent or world space. Enable decoding for an encoded normal map." };

	private Value TransformNormal( GraphNode node )
	{
		if ( ConnectedInput( node, "Input" ) is not {} connected )
			return new( SelectChoice( node, NormalTo, space => space == (int)NormalOutputSpace.World ? "i.Normal" : "float3( 0, 0, 1 )" ), 3 );

		var input = connected.As( 3 );
		var normal = Select( node, Decode, $"DecodeNormal( {input} )", input );
		var tangent = SelectChoice( node, NormalFrom, space => space == (int)DirectionSpace.Tangent ? normal :
			$"mul( {MeshFrame( (DirectionSpace)space )}, {normal} )" );
		return new( SelectChoice( node, NormalTo, space => space == (int)NormalOutputSpace.Tangent ? tangent :
			$"TransformNormal( {tangent}, i.Normal, i.TangentU, i.TangentV )" ), 3 );
	}

	private static readonly ShaderChoice DirectionFrom = new ShaderChoice<DirectionSpace>( "InputSpace", defaultValue: DirectionSpace.Object )
		{ Description = "Choose the coordinate system of the input direction or offset." };
	private static readonly ShaderChoice DirectionTo = new ShaderChoice<DirectionSpace>( "OutputSpace", defaultValue: DirectionSpace.World )
		{ Description = "Use World for the Position Offset socket." };
	private static readonly ShaderInput Direction = new( "Direction", 3 )
		{ Description = "A direction or displacement. Translation and object scale do not affect its length." };

	internal static readonly NodeDefinition TransformDirectionNode = new( "TransformDirection", ["Direction"], ["Result"],
		(c, n, _) => c.TransformDirection( n ), InputWidth: 3, ResultWidth: 3, Parameters: [Direction], Category: "Transform",
		Aliases: ["Object To World", "World To Object", "Transform Vector"] )
	{
		Domain = NodeDomain.Surface, Choices = [DirectionFrom, DirectionTo], IsPure = true,
		Description = "Rotate a direction or offset between object, tangent and world space. Use Object to World to move vertices along the model's local axes."
	};

	private Value TransformDirection( GraphNode node )
	{
		var input = Operand( node, Direction ).As( 3 );
		if ( !preview && DirectionFrom.Read( node ) == DirectionTo.Read( node ) ) return new( input, 3 );

		var tangent = SelectChoice( node, DirectionFrom, space => space == (int)DirectionSpace.Tangent ? input :
			$"mul( {DirectionFrame( (DirectionSpace)space )}, {input} )" );
		if ( preview ) tangent = Local( new( tangent, 3 ) ).Code;
		var result = SelectChoice( node, DirectionTo, space => space == (int)DirectionSpace.Tangent ? tangent :
			$"mul( {tangent}, {DirectionFrame( (DirectionSpace)space )} )" );

		// Match the saved shader's exact passthrough even on meshes with missing tangents.
		if ( !preview ) return new( result, 3 );
		var from = PreviewBindings[(node.Id, DirectionFrom.Name)];
		var to = PreviewBindings[(node.Id, DirectionTo.Name)];
		return new( $"({from} == {to} ? {input} : {result})", 3 );
	}

	// The two frames follow the same vertex through skinning. The fourth tangent
	// component keeps the V axis pointing the right way on mirrored UV islands.
	private string MeshFrame( DirectionSpace space )
	{
		if ( space == DirectionSpace.World ) return "float3x3( i.TangentU, i.TangentV, i.Normal )";
		var normal = ObjectGeometry( "ObjectNormal" ).Code;
		var tangent = ObjectGeometry( "ObjectTangent" ).Code;
		return $"float3x3( {tangent}.xyz, cross( {normal}, {tangent}.xyz ) * {tangent}.w, {normal} )";
	}

	private string DirectionFrame( DirectionSpace space )
	{
		if ( vertexStage ) return MeshFrame( space );

		// Interpolated axes lose length and orthogonality near seams and poles.
		Declare( "helper:directionFrame", """
			float3x3 sg_directionFrame( float3 n, float3 u, float handedness )
			{
			    float3 v = cross( n, u );
			    v *= rsqrt( max( dot( v, v ), 1e-20 ) );
			    return float3x3( cross( v, n ), handedness < 0 ? -v : v, n );
			}
			""" );
		if ( space == DirectionSpace.World )
		{
			// The surface normal faces the viewer, but the model axes do not change on back faces.
			const string n = "(i.FrontFace ? i.Normal : -i.Normal)";
			return $"sg_directionFrame( {n}, i.TangentU, dot( cross( {n}, i.TangentU ), i.TangentV ) )";
		}
		var normal = ObjectGeometry( "ObjectNormal" ).Code;
		var tangent = ObjectGeometry( "ObjectTangent" ).Code;
		return $"sg_directionFrame( normalize( {normal} ), {tangent}.xyz, {tangent}.w )";
	}
}
