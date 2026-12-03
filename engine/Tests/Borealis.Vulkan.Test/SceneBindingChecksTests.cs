using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;

namespace BorealisVulkanTests;

/// <summary>
/// Scene draws (material objects' and surfaces' bindings, resolved in the backend context, not the drawer) say once, in
/// development builds, when a texture of another shape than the binding's binds the placeholder: a cube given to a
/// <c>Texture2D</c>. It drew black with no word.
/// </summary>
[TestClass]
public class SceneBindingChecksTests : GpuTest
{
	[TestMethod]
	public void ASceneTextureOfTheWrongShapeIsSaid()
	{
		var (checks, report) = (ShaderDrawer.CheckBindingsByDefault, BindingChecks.DefaultReport);
		var said = new List<string>();
		ShaderDrawer.CheckBindingsByDefault = true;
		BindingChecks.DefaultReport = m =>
		{
			lock ( said ) said.Add( m );
		};

		try
		{
			using var backend = new BackendDevice( Device );
			var handle = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "Cube stand-in" ) );
			var name = $"Albedo{Guid.NewGuid():N}";
			using var cube = new BackendTexture( backend, handle, new Borealis.TextureDesc { Width = 4, Height = 4, Cube = true, Mips = 1 }, "a sky cube" );
			var resource = new ShaderResource( 1, 46, BindingType.SampledTexture, 1, SpirvImageDimension.Texture2D, ShaderStages.Fragment, ShaderResourceKind.Texture,
				new ShaderVariable { Name = name, Attribute = name }, default );

			var binding = BackendContext.TextureBinding( Device, backend.Defaults, cube, ImageLayout.ShaderRead, resource );
			Assert.AreNotEqual( handle, binding.Texture, "the placeholder binds" );
			lock ( said ) Assert.AreEqual( 1, said.Count( s => s.Contains( $"'{name}' is a Texture2D and was given 'a sky cube', a TextureCube", StringComparison.Ordinal ) ), string.Join( "\n", said ) );

			BackendContext.TextureBinding( Device, backend.Defaults, cube, ImageLayout.ShaderRead, resource );
			lock ( said ) Assert.AreEqual( 1, said.Count( s => s.Contains( name, StringComparison.Ordinal ) ), "said once" );
		}
		finally
		{
			ShaderDrawer.CheckBindingsByDefault = checks;
			BindingChecks.DefaultReport = report;
		}
	}
}
