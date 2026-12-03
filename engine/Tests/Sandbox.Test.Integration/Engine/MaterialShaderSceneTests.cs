namespace EngineTests;

/// <summary>
/// A material's shader set in code (<see cref="Material.Shader"/>) is the shader the scene draws it with on Borealis.Vulkan
/// (<c>MirrorContent.Material</c>): a copy of a file's material switched to glass is glass, with nothing else set on it, and
/// switched back it's opaque again.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialShaderSceneTests
{
	[TestMethod]
	public void ACopySwitchedToGlassIsGlassInTheScene()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var copy = Material.Load( "materials/default.vmat" ).CreateCopy();
			var plain = Sandbox.Rendering.Bridge.MirrorContent.Material( copy );
			Assert.IsNotNull( plain );
			Assert.IsFalse( plain.IsTranslucent, "default.vmat is opaque" );

			copy.Shader = Shader.Load( "shaders/glass.shader" );
			Assert.IsTrue( copy.ChangedInCode, "a shader set in code is a change the file doesn't have" );
			var glass = Sandbox.Rendering.Bridge.MirrorContent.Material( copy );
			Assert.IsNotNull( glass );
			Assert.IsTrue( glass.IsTranslucent, $"switched to glass, the scene draws it as glass ({glass.GetType().Name})" );
			Assert.AreSame( glass, Sandbox.Rendering.Bridge.MirrorContent.Material( copy ), "made once" );

			copy.Set( "g_flRefractionStrength", 1.05f );
			Assert.AreSame( glass, Sandbox.Rendering.Bridge.MirrorContent.Material( copy ), "a value set later lands on the same material" );

			copy.Shader = Shader.Load( "shaders/complex.shader" );
			var back = Sandbox.Rendering.Bridge.MirrorContent.Material( copy );
			Assert.IsFalse( back.IsTranslucent, "switched back, it's opaque again" );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	sealed class DeviceHost( Borealis.GpuDevice device ) : Borealis.RenderHost
	{
		public override Borealis.GpuDevice Device => device;
	}
}
