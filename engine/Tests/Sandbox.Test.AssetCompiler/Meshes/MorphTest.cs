using Borealis.Source2.Models;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class MorphTest
{
	readonly List<string> warnings = [];

	static string Read( string expression ) =>
		string.Join( " ", FlexExpression.Parse( expression ).Select( x => x.Operator is FlexOperator.CONST && x.Name is null ? $"{x.Value}" : x.Name is null ? $"{x.Operator}" : $"{x.Operator}:{x.Name}" ) );

	[TestMethod]
	public void ExpressionsAreRead()
	{
		Assert.AreEqual( "FETCH1:a FETCH1:b -2.5 MUL ADD FETCH1:c FETCH2:d MAX 2 DIV SUB", Read( "a + b * -2.5 - max( c, %d ) / 2" ) );
		Assert.AreEqual( "FETCH1:a FETCH1:b ADD NEG 0.1 MUL", Read( "-(a+b)*1e-1f" ) );
		Assert.AreEqual( "FETCH1:lid-up FETCH1:b SUB", Read( "lid-up /* up */ - b // the rest" ) );
		Assert.AreEqual( "FETCH1:x 0 1 0 0.5 REMAPVALCLAMPED", Read( "remapValClamped( x, 0, 1, 0, .5 )" ) );
		Assert.AreEqual( "0 1 2 3 CONST:cycle NWAY:amount", Read( "NWay( 0, 1, 2, 3, cycle, amount )" ) );
	}

	[TestMethod]
	[DataRow( "" )]
	[DataRow( "a +" )]
	[DataRow( "a b" )]
	[DataRow( "(a" )]
	[DataRow( "a )" )]
	[DataRow( "max( a )" )]
	[DataRow( "sum( a, b )" )]
	[DataRow( "1.2.3" )]
	[DataRow( "% a" )]
	[DataRow( "NWay( 0, 1, 2, 3, 4, a )" )]
	[DataRow( "a; b" )]
	public void BadExpressionsAreErrors( string expression ) => Assert.ThrowsException<CompileException>( () => Read( expression ) );

	[TestMethod]
	public void EndlessExpressionsAreErrors()
	{
		Assert.ThrowsException<CompileException>( () => Read( new string( '(', 100_000 ) ) );
		Assert.ThrowsException<CompileException>( () => Read( new string( '-', 100_000 ) ) );
		Assert.ThrowsException<CompileException>( () => Read( string.Join( "+", Enumerable.Repeat( "a", 100_000 ) ) ) );
	}

	/// <summary>A strip of quads across Y with a shape for each name, that moves the vertices past an X.</summary>
	static SourceMesh Strip( int quads, bool balanced, params (string Name, float Past)[] shapes )
	{
		var mesh = new SourceMesh
		{
			Name = "face",
			Positions = [.. Enumerable.Range( 0, (quads + 1) * 2 ).Select( i => new Vector3( i / 2, i % 2, 0 ) )],
			Corners = [.. Enumerable.Range( 0, quads ).SelectMany( i => new[] { i * 2, i * 2 + 2, i * 2 + 3, i * 2 + 1 } )],
			FaceSizes = [.. Enumerable.Repeat( 4, quads )],
			FaceMaterials = new int[quads],
		};
		mesh.Materials.Add( new() { Name = "skin" } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = new int[mesh.Corners.Length] } );
		if ( balanced ) mesh.Streams.Add( new( "balance", 0, 1 ) { Values = [.. mesh.Positions.Select( x => x.x / quads )], Corners = [.. mesh.Corners] } );
		foreach ( var (name, past) in shapes )
		{
			var moved = Enumerable.Range( 0, mesh.Positions.Length ).Where( x => mesh.Positions[x].x > past ).ToArray();
			mesh.Shapes.Add( new()
			{
				Name = name,
				Vertices = moved,
				Positions = [.. moved.Select( x => new Vector3( 0, -0.25f, mesh.Positions[x].x ) )],
				NormalCorners = [.. Enumerable.Range( 0, mesh.Corners.Length ).Where( x => moved.Contains( mesh.Corners[x] ) )],
				Normals = [.. mesh.Corners.Where( moved.Contains ).Select( x => new Vector3( mesh.Positions[x].x / quads, 0, 0 ) )],
			} );
		}
		return mesh;
	}

	MorphSet RulesOf( SourceMesh mesh, SourceMorphControl[] controls, params SourceMorphRule[] rules )
	{
		var data = new Kv3ObjectValue( [] );
		new FlexRules( mesh, controls, rules, warnings.Add ).Write( data );
		return MorphSet.Read( Kv3BinaryWriter.Write( data, Kv3Format.Generic ) );
	}

	/// <summary>How far each target is on for what the controllers are set to.</summary>
	static Dictionary<string, float> Run( MorphSet set, params (string Name, float Value)[] controllers )
	{
		var values = set.Controllers.Select( x => controllers.FirstOrDefault( y => y.Name == x.Name ).Value ).ToArray();
		var weights = new float[set.FlexDescs.Count];
		set.RunFlexRules( values, weights );
		return set.FlexDescs.Zip( weights ).ToDictionary( x => x.First, x => x.Second );
	}

	[TestMethod]
	public void RulesMoveTargets()
	{
		var set = RulesOf( Strip( 4, false, ("smile", 1), ("open", 1), ("rest", 1) ), [new( "smile" ), new( "jaw", Min: -1, Max: 2 ), new( "cycle" )],
			new( "smile", "smile" ), new( "open", "max( jaw * 0.5, 0 ) * (1 - %smile)" ), new( "third", "NWay( 0, 0.25, 0.5, 1, cycle, jaw )" ) );
		CollectionAssert.AreEqual( new[] { "smile", "open", "rest", "third" }, set.FlexDescs.ToArray() );
		Assert.AreEqual( new FlexController( "jaw", "default", -1, 2 ), set.Controllers[1] );

		var weights = Run( set, ("smile", 0.25f), ("jaw", 2), ("cycle", 0.4f) );
		Assert.AreEqual( 0.25f, weights["smile"] );
		Assert.AreEqual( 0.75f, weights["open"] );
		Assert.AreEqual( 0, weights["rest"] );
		Assert.AreEqual( 2, weights["third"] );
		Assert.AreEqual( 1, Run( set, ("jaw", 2), ("cycle", 0.75f) )["third"], 1e-5f );
		Assert.AreEqual( 0, warnings.Count );
	}

	[TestMethod]
	public void StereoControlsHaveHalves()
	{
		var controls = new SourceMorphControl[] { new( "blink", Stereo: true ), new( "jaw" ) };
		var rules = new SourceMorphRule[] { new( "blink", "blink" ), new( "open", "jaw" ), new( "both", "jaw * %blink" ) };
		var shapes = new[] { ("blink", 1f), ("open", 1f), ("both", 1f) };
		var set = RulesOf( Strip( 4, true, shapes ), controls, rules );
		CollectionAssert.AreEqual( new[] { "blinkL", "blinkR", "open", "bothL", "bothR" }, set.FlexDescs.ToArray() );
		CollectionAssert.AreEqual( new[] { "right_blink", "left_blink", "jaw" }, set.Controllers.Select( x => x.Name ).ToArray() );
		var weights = Run( set, ("right_blink", 1), ("left_blink", 0.5f), ("jaw", 0.5f) );
		Assert.AreEqual( (0.5f, 1f, 0.5f, 0.25f, 0.5f), (weights["blinkL"], weights["blinkR"], weights["open"], weights["bothL"], weights["bothR"]) );

		// Without knowing which half vertices are on, it all goes by the left
		var whole = RulesOf( Strip( 4, false, shapes ), controls, rules );
		CollectionAssert.AreEqual( new[] { "blink", "open", "both" }, whole.FlexDescs.ToArray() );
		Assert.AreEqual( 0.5f, Run( whole, ("right_blink", 1), ("left_blink", 0.5f) )["blink"] );
	}

	[TestMethod]
	public void ControlsWithBothSidesAreTogether()
	{
		var set = RulesOf( Strip( 4, false, ("a", 1) ), [new( "left_brow" ), new( "jaw" ), new( "right_brow" ), new( "left_ear" ), new( "JAW" )] );
		CollectionAssert.AreEqual( new[] { "right_brow", "left_brow", "jaw", "left_ear" }, set.Controllers.Select( x => x.Name ).ToArray() );
	}

	[TestMethod]
	public void RulesThatCantWorkAreLeftOut()
	{
		var set = RulesOf( Strip( 4, false, ("a", 1), ("b", 1), ("mouth open", 1) ), [new( "a" ), new( "mouth open" )], new( "a", "a + nothing" ), new( "b", "a *" ), new( "mouth open", "mouth open" ) );
		Assert.AreEqual( 1, set.Rules.Count );
		Assert.AreEqual( 2, set.Rules[0].Flex );
		Assert.AreEqual( 2, warnings.Count );
		StringAssert.Contains( warnings[0], "nothing" );
	}

	[TestMethod]
	public void RectanglesHaveEachUsedTexelOnce()
	{
		var random = new Random( 3 );
		foreach ( var (width, height, amount) in ((int, int, float)[])[(100, 100, 0.02f), (700, 40, 1), (64, 64, 0), (33, 200, 0.5f), (4, 4, 1)] )
		{
			// Only on one side, as shapes are
			var used = Enumerable.Range( 0, width * height ).Select( i => i % width < width / 3 + 1 && random.NextSingle() < amount ).ToArray();
			var found = MorphRectangles.Find( used, width, 16, 64 );
			var covered = new int[used.Length];
			foreach ( var rectangle in found )
			{
				Assert.IsTrue( rectangle.Width is > 0 and <= 64 && rectangle.Height is > 0 and <= 64 );
				for ( var y = rectangle.Y; y < rectangle.Y + rectangle.Height; y++ )
					for ( var x = rectangle.X; x < rectangle.X + rectangle.Width; x++ ) covered[y * width + x]++;
			}
			Assert.IsTrue( covered.All( x => x <= 1 ) );
			Assert.IsTrue( used.Zip( covered ).All( x => !x.First || x.Second == 1 ) );
		}
	}

	[TestMethod]
	public void AtlasHasRoomForAll()
	{
		var random = new Random( 9 );
		var sizes = Enumerable.Range( 0, 200 ).Select( _ => (Width: random.Next( 1, 60 ), Height: random.Next( 1, 60 )) ).ToArray();
		var (size, places) = AtlasPacker.Pack( sizes, 1024 ).Value;
		var used = new bool[size * size];
		for ( var i = 0; i < sizes.Length; i++ )
			for ( var y = 0; y < sizes[i].Height; y++ )
				for ( var x = 0; x < sizes[i].Width; x++ )
				{
					ref var texel = ref used[(places[i].Y + y) * size + places[i].X + x];
					Assert.IsFalse( texel );
					texel = true;
				}
		Assert.IsTrue( used.Count( x => x ) > used.Length * 0.8f, "Little is left over" );
		Assert.IsNull( AtlasPacker.Pack( sizes, 256 ) );
		Assert.IsNull( AtlasPacker.Pack( [(2000, 1)], 1024 ) );
	}

	/// <summary>What a morph adds to each vertex, as the engine reads it.</summary>
	static (Vector3 Position, float Speed, Vector3 Normal, float Wrinkle)[] Deltas( CompiledMorphs morphs, string name )
	{
		var set = MorphSet.Read( Kv3BinaryWriter.Write( morphs.Data, Kv3Format.Generic ) );
		var values = new float[set.Width * set.Height, 8];
		foreach ( var rectangle in set.Morphs.Single( x => x.Name == name ).Rects )
		{
			var (width, height) = ((int)MathF.Round( rectangle.UWidthSrc * morphs.TextureSize ), (int)MathF.Round( rectangle.VHeightSrc * morphs.TextureSize ));
			for ( var i = 0; i < width * height * 8; i++ )
			{
				var (x, y, bundle, channel) = (i / 8 % width, i / 8 / width, rectangle.Bundles[i / 4 % 2], i % 4);
				var at = ((int)MathF.Round( bundle.VTopSrc * morphs.TextureSize ) + y) * morphs.TextureSize + (int)MathF.Round( bundle.ULeftSrc * morphs.TextureSize ) + x;
				values[(rectangle.YTopDst + y) * set.Width + rectangle.XLeftDst + x, i % 8] = bundle.Offsets[channel] + bundle.Ranges[channel] * morphs.Texels[at * 4 + channel] / 255;
			}
		}
		return [.. Enumerable.Range( 0, set.Width * set.Height ).Select( i => (new Vector3( values[i, 0], values[i, 1], values[i, 2] ), values[i, 3], new Vector3( values[i, 4], values[i, 5], values[i, 6] ), values[i, 7]) )];
	}

	[TestMethod]
	public void VerticesFindTheirDeltas()
	{
		var mesh = Strip( 300, true, ("up", 100), ("blink", 100), ("nothing", 1000) );
		mesh.Streams.Add( new( "speed", 0, 1 ) { Values = [0.5f], Corners = new int[mesh.Corners.Length] } );
		var made = TestMeshes.Compile( new()
		{
			Name = "Head",
			Mesh = mesh,
			MorphControls = [new( "up" ), new( "blink", Stereo: true )],
			MorphRules = [new( "up", "up" ), new( "blink", "blink" )],
			Wrinkles = new Dictionary<string, (int[], float[])> { ["up"] = ([601], [-0.75f]) },
		} );
		Assert.AreEqual( "models/thing/head_vmorf.vtex", made.Morphs.TexturePath );
		CollectionAssert.AreEquivalent( new[] { "up", "blinkR", "blinkL" }, MorphSet.Read( Kv3BinaryWriter.Write( made.Morphs.Data, Kv3Format.Generic ) ).Morphs.Select( x => x.Name ).ToArray() );

		var positions = TestMeshes.Read( made ).Single().Positions;
		var (up, right, left) = (Deltas( made.Morphs, "up" ), Deltas( made.Morphs, "blinkR" ), Deltas( made.Morphs, "blinkL" ));
		for ( var i = 0; i < positions.Length; i++ )
		{
			var x = positions[i].x;
			if ( x <= 100 )
			{
				Assert.AreEqual( default, up[i], "What isn't moved stays exactly where it is" );
				continue;
			}
			AreClose( new( 0, -0.25f, x ), up[i].Position, 0.7f );
			AreClose( new( x / 300, 0, 0 ), up[i].Normal, 0.003f );
			Assert.AreEqual( 0.5f, up[i].Speed, 0.002f );
			Assert.AreEqual( positions[i] == new Vector3( 300, 1, 0 ) ? -0.75f : 0, up[i].Wrinkle, 0.002f );
			AreClose( new Vector3( 0, -0.25f, x ) * (x / 300), right[i].Position, 0.7f );
			AreClose( new Vector3( 0, -0.25f, x ), right[i].Position + left[i].Position, 1.3f );
		}
	}

	[TestMethod]
	public void DeltasTurnWithTheBone()
	{
		var made = TestMeshes.Compile( new()
		{
			Name = "head",
			Mesh = Strip( 2, false, ("up", 1) ),
			Bones = [new( "neck", -1, new( new( 5, 0, 0 ), Rotation.FromYaw( 90 ) ) )],
			ParentBone = "neck",
			MorphControls = [new( "up" )],
			MorphRules = [new( "up", "up" )],
			Morphs = new() { IncludeSpeed = false, IncludeWrinkle = false },
		} );
		var moved = Deltas( made.Morphs, "up" ).Where( x => x.Position.Length > 0 ).ToArray();
		Assert.AreEqual( 2, moved.Length );
		AreClose( new( 0.25f, 0, 2 ), moved[0].Position, 0.01f );
		AreClose( new( 0, 1, 0 ), moved[0].Normal, 0.01f );
	}

	[TestMethod]
	public void VerticesThatPartAreNotJoined()
	{
		// Two triangles that share an edge until a shape moves one of them away
		static SourceMesh Lips( float move )
		{
			var mesh = new SourceMesh
			{
				Name = "lips",
				Positions = [new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 ), new( 1, 0, 0 ), new( 0, 0, 0 ), new( 0, -1, 0 )],
				Corners = [0, 1, 2, 3, 4, 5],
				FaceSizes = [3, 3],
				FaceMaterials = [0, 0],
			};
			mesh.Materials.Add( new() { Name = "skin" } );
			mesh.Shapes.Add( new() { Name = "open", Vertices = [3, 4, 5], Positions = [new( 0, move, 0 ), new( 0, move, 0 ), new( 0, move, 0 )] } );
			mesh.Shapes.Add( new() { Name = "same", Vertices = [0, 1, 3, 4], Positions = [new( 1 ), new( 2 ), new( 2 ), new( 1 )] } );
			return mesh;
		}

		SourceMorphControl[] controls = [new( "open" )];
		Assert.AreEqual( 6, TestMeshes.Compile( new() { Mesh = Lips( -1 ), MorphControls = controls } ).VertexCount );
		var closed = Lips( -1 );
		closed.Shapes.RemoveAt( 0 );
		Assert.AreEqual( 4, TestMeshes.Compile( new() { Mesh = closed, MorphControls = controls } ).VertexCount, "Those that move together are one" );
	}

	[TestMethod]
	public void ShapesNothingMovesAreLeftOut()
	{
		Assert.IsNull( TestMeshes.Compile( new() { Mesh = Strip( 2, false, ("up", 0) ) } ).Morphs );
		Assert.IsNull( TestMeshes.Compile( new() { Mesh = Strip( 2, false, ("up", 100) ), MorphControls = [new( "up" )] } ).Morphs, "It moves nothing" );
	}

	static void AreClose( Vector3 expected, Vector3 actual, float tolerance ) => Assert.IsTrue( expected.Distance( actual ) <= tolerance, $"{actual} isn't {expected}" );
}
