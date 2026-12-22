using System;
using System.Linq;

namespace ReflectionTests;

[TestClass]
public class GraphicsTierTests
{
	[TestMethod]
	public void DrawingPrimitivesDoNotReferenceTheEngineOrUi()
	{
		var assembly = typeof( ImageFormat ).Assembly;
		Assert.AreEqual( "Sandbox.Graphics", assembly.GetName().Name );
		Assert.AreSame( assembly, typeof( BlendMode ).Assembly );
		Assert.AreSame( assembly, typeof( FontManager ).Assembly );
		Assert.AreSame( assembly, typeof( Bitmap ).Assembly );
		Assert.AreSame( assembly, typeof( Resource ).Assembly );
		Assert.AreSame( assembly, typeof( ResourceId ).Assembly );
		Assert.AreSame( assembly, typeof( ResourceLoadContext ).Assembly );
		Assert.AreSame( assembly, typeof( Texture ).Assembly );
		Assert.AreSame( assembly, typeof( GpuBuffer ).Assembly );
		Assert.AreSame( assembly, typeof( RenderAttributes ).Assembly );
		Assert.AreSame( assembly, typeof( Material ).Assembly );
		Assert.AreSame( assembly, typeof( Shader ).Assembly );
		Assert.AreSame( assembly, typeof( ComputeShader ).Assembly );
		Assert.IsFalse( assembly.GetReferencedAssemblies().Any( x => x.Name is "Sandbox.Engine" or "Sandbox.UI" or "Sandbox.Navigation" ) );
	}

	[TestMethod]
	public void MovedGraphicsTypesRemainAvailableToSandboxedCode()
	{
		var result = CompilingTests.CodeAccess.CodeAccessGate.Verify( """
			public static class GraphicsProbe
			{
				public static Sandbox.ImageFormat Format => Sandbox.ImageFormat.RGBA8888;
				public static Sandbox.BlendMode Blend => Sandbox.BlendMode.PremultipliedAlpha;
				public static Sandbox.ResourceId Resource => new() { Path = "textures/example.vtex" };
				public static Sandbox.RenderAttributes Attributes() => new();
				public static Sandbox.Material Material() => Sandbox.Material.Create( "probe", "shaders/ui.shader" );
				public static Sandbox.Texture Texture() => Sandbox.Texture.Create( 2, 2 ).Finish();
				public static byte[] Image()
				{
					using var image = new Sandbox.Bitmap( 2, 2 );
					image.Clear( Color.Red );
					return image.ToPng();
				}
			}
			""" );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}

	[TestMethod]
	public void EngineFacadePreservesAlreadyRegisteredForwardedTypes()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		try
		{
			library.AddAssembly( typeof( Sandbox.Time ).Assembly, false );
			var descriptions = new[] { typeof( Sandbox.Time ), typeof( Sandbox.TaskSource ), typeof( Sandbox.MouseButtons ) }
				.Select( type => library.GetType( type ) ).ToArray();
			foreach ( var description in descriptions ) Assert.IsNotNull( description );
			// Snapshot the actual lookup entries: declared overloads can share a member identity.
			var members = descriptions.SelectMany( type => type.DeclaredMembers )
				.Select( member => library.GetMemberByIdent( member.Identity ) ).Where( member => member is not null ).Distinct().ToArray();
			Assert.IsTrue( members.Length > 0 );

			library.AddAssembly( typeof( Sandbox.EngineLoop ).Assembly, false );
			foreach ( var description in descriptions )
				Assert.AreSame( description, library.GetType( description.TargetType ) );
			foreach ( var member in members )
				Assert.AreSame( member, library.GetMemberByIdent( member.Identity ), $"{member.TypeDescription.TargetType}.{member.Name}" );
			Assert.IsNotNull( library.GetType( typeof( Sandbox.UI.Panel ) ), "The facade still registers missing forwarded types." );
		}
		finally
		{
			library.Dispose();
		}
	}

	[TestMethod]
	public void EngineFacadeStillRegistersMovedDrawingTypes()
	{
		var library = new Sandbox.Internal.TypeLibrary();
		try
		{
			library.AddAssembly( typeof( Sandbox.EngineLoop ).Assembly, false );
			Assert.AreEqual( typeof( ImageFormat ), library.GetType( typeof( ImageFormat ) ).TargetType );
			Assert.AreEqual( typeof( BlendMode ), library.GetType( typeof( BlendMode ) ).TargetType );
			Assert.AreEqual( typeof( Sandbox.UI.Panel ), library.GetType( typeof( Sandbox.UI.Panel ) ).TargetType );
		}
		finally
		{
			library.Dispose();
		}
	}
}
