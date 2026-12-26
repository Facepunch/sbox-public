using System;
using System.IO;
using Borealis.Backend;
using Sandbox.Engine.Shaders;
using Sandbox.Tasks;

namespace EngineTests;

/// <summary>
/// A shader path that finds another shader (a mount changing what it finds, a rewrite of its file) as the renderer draws
/// with it: the draws recording meanwhile keep the shader and file they had, and at the frame's handoff the materials of
/// that path, and only that path, take the new shader with their values. A shader compiled while running doesn't make
/// other paths forget which shader their materials hold.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisVulkanShaderReplacementTest
{
	sealed class DeviceHost( Borealis.GpuDevice device ) : Borealis.RenderHost
	{
		public override Borealis.GpuDevice Device => device;
	}

	static byte[] CoreUnlit() => Borealis.Content.ContentFiles.FindGame().Read( "shaders/unlit.shader" );

	static float[] Value( BorealisVulkanRenderBackend borealis, Material material, string name ) => (borealis.MaterialFile( material ) as BackendMaterial)?.Value( name );

	/// <summary>
	/// <c>post/r3_remount</c> and <c>shaders/post/r3_remount.shader</c> find the same file until a mount brings
	/// <c>post/r3_remount.shader</c>: only the first's material moves, at the handoff, with its values; draws of it recorded
	/// before the handoff keep the old shader and its file.
	/// </summary>
	[TestMethod]
	public void ARemountMovesOnlyThePathsMaterialsAtTheHandoff()
	{
		TestGraphics.Require();
		var folder = Directory.CreateTempSubdirectory( "borealis-r3-remount-" );
		var shared = Path.Combine( folder.FullName, "shared.shader_c" );
		var mountedFile = Path.Combine( folder.FullName, "mounted.shader_c" );
		File.WriteAllBytes( shared, CoreUnlit() );
		File.WriteAllBytes( mountedFile, CoreUnlit() );
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var content = borealis.Services.Content;
			long mounts = 0;
			var mounted = false;
			content.SourcesVersion = () => System.Threading.Interlocked.Read( ref mounts );
			content.Resolve = path => path.Equals( "shaders/post/r3_remount.shader_c", StringComparison.OrdinalIgnoreCase ) ? shared
				: mounted && path.Equals( "post/r3_remount.shader_c", StringComparison.OrdinalIgnoreCase ) ? mountedFile : null;

			var first = Material.Create( "r3_first", "post/r3_remount" );
			var second = Material.Create( "r3_second", "shaders/post/r3_remount.shader" );
			first.Set( "g_vR3Value", new Vector4( 1, 2, 3, 4 ) );
			second.Set( "g_vR3Value", new Vector4( 5, 6, 7, 8 ) );
			var (before, _) = borealis.PrepareDraw( first );
			var (secondBefore, _) = borealis.PrepareDraw( second );
			if ( before is null ) Assert.Inconclusive( "The shared shader didn't load" );
			Assert.AreSame( before, secondBefore, "both paths find the same file" );
			var file = borealis.MaterialFile( first );

			mounted = true;
			System.Threading.Interlocked.Increment( ref mounts );
			for ( int draw = 0; draw < 3; draw++ )
			{
				var (during, _) = borealis.PrepareDraw( first );
				Assert.AreSame( before, during, $"draw {draw}: recorded before the handoff, on the shader it had" );
				Assert.AreSame( before, (borealis.MaterialFile( first ) as BackendMaterial)?.Shader, "with its file on it" );
			}

			borealis.NextFrame();
			var (after, _) = borealis.PrepareDraw( first );
			Assert.AreNotSame( before, after, "the mount's shader after the handoff" );
			Assert.AreSame( file, borealis.MaterialFile( first ), "the same material, moved" );
			Assert.AreSame( after, (borealis.MaterialFile( first ) as BackendMaterial)?.Shader );
			CollectionAssert.AreEqual( new float[] { 1, 2, 3, 4 }, Value( borealis, first, "g_vR3Value" ) );

			var (secondAfter, _) = borealis.PrepareDraw( second );
			Assert.AreSame( before, secondAfter, "the other path still finds the shared file" );
			Assert.AreSame( before, (borealis.MaterialFile( second ) as BackendMaterial)?.Shader, "and its material keeps it" );
			CollectionAssert.AreEqual( new float[] { 5, 6, 7, 8 }, Value( borealis, second, "g_vR3Value" ) );
			GC.KeepAlive( first );
			GC.KeepAlive( second );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			folder.Delete( recursive: true );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Draw A, compile B while running, then A's file is rewritten: A's material still moves to its new shader at the
	/// handoff, with its values (compiling B didn't forget which shader A's material holds).
	/// </summary>
	[TestMethod]
	public void CompilingAnotherShaderKeepsARewrittenShadersMaterialValues()
	{
		TestGraphics.Require();
		var folder = Directory.CreateTempSubdirectory( "borealis-r3-compile-" );
		var a = Path.Combine( folder.FullName, "a.shader_c" );
		File.WriteAllBytes( a, CoreUnlit() );
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			var content = borealis.Services.Content;
			content.Resolve = path => path.Equals( "shaders/r3_a.shader_c", StringComparison.OrdinalIgnoreCase ) ? a : null;
			var material = Material.Create( "r3_a", "shaders/r3_a.shader" );
			material.Set( "g_vR3Value", new Vector4( 1, 2, 3, 4 ) );
			var (before, _) = borealis.PrepareDraw( material );
			if ( before is null ) Assert.Inconclusive( "A didn't load" );

			borealis.ShaderCompiled( "shaders/r3_b.shader", CoreUnlit() );
			File.WriteAllBytes( a, CoreUnlit() );
			File.SetLastWriteTimeUtc( a, DateTime.UtcNow.AddMinutes( 1 ) );
			borealis.Services.Shaders.FileWritten( "/shaders/r3_a.shader_c" );
			borealis.PrepareDraw( material );
			borealis.NextFrame();

			var (after, _) = borealis.PrepareDraw( material );
			Assert.AreNotSame( before, after, "the rewrite's shader" );
			Assert.AreSame( after, (borealis.MaterialFile( material ) as BackendMaterial)?.Shader, "its material moved to it" );
			CollectionAssert.AreEqual( new float[] { 1, 2, 3, 4 }, Value( borealis, material, "g_vR3Value" ) );
			GC.KeepAlive( material );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			folder.Delete( recursive: true );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// Recompiled SLGC <c>.shader_c</c> bytes handed to <see cref="BorealisVulkanRenderBackend.ShaderCompiled"/>
	/// must reach the running backend without throwing a legacy VFX header error and must rebind live materials.
	/// </summary>
	[TestMethod]
	public void RecompiledSlangShaderReachesRunningBackendAndUpdatesMaterials()
	{
		TestGraphics.Require();
		var folder = EngineFileSystem.Root.GetFullPath( $"/.source2/shadercache/compiled/tests/slang_hotload_{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		var sourcePath = Path.Combine( folder, "slang_hotload_live.shader" );
		const string relativePath = "shaders/slang_hotload_live.shader";
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var host = Borealis.RenderHost.Current;
		Borealis.RenderHost.Current = new DeviceHost( borealis.Services );
		try
		{
			ShaderCompile.Results CompileSlang( string color )
			{
				File.WriteAllText( sourcePath, $$"""
					#include "sbox/pass.slangh"
					Mode( Default );
					[shader( "pixel" )]
					float4 MainPs() : SV_Target0 { return float4( {{color}} ); }
					""" );
				return AsyncPump.RunSynchronously( () => ShaderCompile.Compile( sourcePath, relativePath, new ShaderCompileOptions { ForceRecompile = true, ConsoleOutput = false }, default ) );
			}

			var v1 = CompileSlang( "1, 0, 0, 1" );
			Assert.IsTrue( v1.Success && v1.Slang && v1.CompiledShader is not null );

			borealis.ShaderCompiled( relativePath, v1.CompiledShader );

			var material = Material.Create( "slang_hotload_live", relativePath );
			material.Set( "g_vKeepValue", new Vector4( 1, 2, 3, 4 ) );
			var (before, _) = borealis.PrepareDraw( material );
			Assert.IsNotNull( before, "SLGC shader handed via ShaderCompiled must load on the running backend." );
			Assert.AreSame( before, (borealis.MaterialFile( material ) as BackendMaterial)?.Shader );

			var v2 = CompileSlang( "0, 1, 0, 1" );
			Assert.IsTrue( v2.Success && v2.Slang && v2.CompiledShader is not null );

			borealis.ShaderCompiled( relativePath, v2.CompiledShader );

			var (after, _) = borealis.PrepareDraw( material );
			Assert.IsNotNull( after );
			Assert.AreNotSame( before, after, "Recompiled SLGC shader must replace the previous shader instance." );
			Assert.AreSame( after, (borealis.MaterialFile( material ) as BackendMaterial)?.Shader, "Live material must rebind to the recompiled SLGC shader." );
			CollectionAssert.AreEqual( new float[] { 1, 2, 3, 4 }, Value( borealis, material, "g_vKeepValue" ) );
			GC.KeepAlive( material );
		}
		finally
		{
			Borealis.RenderHost.Current = host;
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
