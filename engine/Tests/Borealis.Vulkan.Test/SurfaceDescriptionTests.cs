using Sandbox.ShaderCompiler;

namespace BorealisVulkanTests;

/// <summary>
/// A surface's description for game code's typed class (<see cref="SurfaceDescription"/>): written by the engine from a
/// surface's reflection and read by Sandbox.Generator through the same type, so writer and reader can't disagree.
/// </summary>
[TestClass]
public class SurfaceDescriptionTests
{
	/// <summary>
	/// A surface's description for game code's typed class reads back as the engine wrote it (<see cref="SurfaceDescription"/>,
	/// the one reader Sandbox.Generator compiles in): every field, a field <c>Material.Set</c> can't reach left out, and
	/// text that would break a line kept on it.
	/// </summary>
	[TestMethod]
	public void DescriptionsReadAsTheyAreWritten()
	{
		var layout = Sandbox.ShaderCompiler.MaterialLayout.Create( "Rock", [
			new MaterialField( "Tint", MaterialFieldKind.Float, 3, 0, [1, 0.5f, 0.25f], "Color\tTab", null, null, false ),
			new MaterialField( "Roughness", MaterialFieldKind.Float, 1, 0, [0.5f], "Rough", 0, 2, false ),
			new MaterialField( "Color", MaterialFieldKind.Texture2D, 1, 0, null, "Color", null, null, true ),
			new MaterialField( "Layers", MaterialFieldKind.UInt, 1, 0, [3], null, null, null, false ) { Source = "g_nLayers" },
		] );
		var text = MaterialClassWriter.Describe( new CompiledShader { Name = "Rock", Material = layout, Path = "C:/x/rock.shader", Passes = new Dictionary<string, CompiledPass>() }, "shaders\\rock.shader" );
		Assert.IsTrue( text.StartsWith( MaterialClassWriter.DescriptionHeader + "\n", StringComparison.Ordinal ) );

		var read = SurfaceDescription.Read( text );
		Assert.AreEqual( "Rock", read.Type );
		Assert.AreEqual( "shaders/rock.shader", read.Shader );
		Assert.AreEqual( "rock.shader", read.File );
		CollectionAssert.AreEqual( new[] { "Tint", "Roughness", "Color", "Layers" }, read.Fields.Select( f => f.Name ).ToArray() );
		CollectionAssert.AreEqual( new[] { 1, 0.5f, 0.25f }, read.Fields[0].Default );
		Assert.AreEqual( "Color Tab", read.Fields[0].Group, "a tab in a group stays in its column" );
		Assert.AreEqual( 0f, read.Fields[1].Min );
		Assert.AreEqual( 2f, read.Fields[1].Max );
		Assert.IsNull( read.Fields[2].Default, "a texture has no default" );
		Assert.IsTrue( read.Fields[2].Srgb );
		Assert.AreEqual( "texture", read.Fields[2].Kind );
		Assert.AreEqual( "g_nLayers", read.Fields[3].SetName );
		Assert.AreEqual( "uint", read.Fields[3].Kind );
		Assert.AreEqual( text, read.Write(), "written again, the same text" );

		Assert.IsNull( SurfaceDescription.Read( text.Replace( "sbox-surface\t1", "sbox-surface\t2" ) ), "another version" );
		Assert.IsNull( SurfaceDescription.Read( null ) );
	}
}
