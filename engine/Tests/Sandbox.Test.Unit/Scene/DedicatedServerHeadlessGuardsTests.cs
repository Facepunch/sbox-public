using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sandbox;
using Sandbox.Engine;
using Sandbox.Internal;
using Zio;

namespace SceneTests;

[TestClass]
[DoNotParallelize]
public class DedicatedServerHeadlessGuardsTests
{
	static readonly PropertyInfo HeadlessProperty = typeof( Application ).GetProperty( nameof( Application.IsHeadless ), BindingFlags.Static | BindingFlags.Public );
	static readonly PropertyInfo DedicatedProperty = typeof( Application ).GetProperty( nameof( Application.IsDedicatedServer ), BindingFlags.Static | BindingFlags.Public );

	[TestMethod]
	public void SdlEventsPollReturnsImmediatelyWhenHeadless()
	{
		var isMainThreadField = typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.Static | BindingFlags.NonPublic );
		Assert.IsNotNull( HeadlessProperty );
		Assert.IsNotNull( isMainThreadField );

		var previousHeadless = Application.IsHeadless;
		var previousMainThread = isMainThreadField.GetValue( null );

		try
		{
			HeadlessProperty.SetValue( null, true );
			isMainThreadField.SetValue( null, false );

			// Would fail ThreadSafe.AssertIsMainThread() and native Sdl.PollEvent if not guarded on IsHeadless.
			SdlEvents.Poll();
		}
		finally
		{
			isMainThreadField.SetValue( null, previousMainThread );
			HeadlessProperty.SetValue( null, previousHeadless );
		}
	}

	[TestMethod]
	public void PackageShaderWarmupSkipsScanWhenHeadlessOrBackendDeclinesShaders()
	{
		Assert.IsNotNull( HeadlessProperty );

		var previousHeadless = Application.IsHeadless;
		var previousHandler = PackageShaderWarmup.Handler;

		try
		{
			PackageShaderWarmup.Handler = RenderBackend.CompilePackageShadersOnDefault;

			// Uninitialized RedirectFileSystem has a null files dictionary; any attempt to scan files.Files.Keys throws.
			var uninitialized = (RedirectFileSystem)RuntimeHelpers.GetUninitializedObject( typeof( RedirectFileSystem ) );

			HeadlessProperty.SetValue( null, true );
			Assert.IsFalse( PackageShaderWarmup.Start( uninitialized, "headless-pkg" ) );

			// Non-headless with default NullRenderBackend (!TakesCompiledShaders) also skips scanning.
			HeadlessProperty.SetValue( null, false );
			Assert.IsFalse( RenderBackend.TakesCompiledShaders );
			Assert.IsFalse( PackageShaderWarmup.Start( uninitialized, "no-vulkan-pkg" ) );

			// Custom test handlers (as used by PackageShaderWarmupTests) still scan and receive shader paths.
			var redirect = RedirectFileSystem.Create( null );
			var filesField = typeof( RedirectFileSystem ).GetField( "files", BindingFlags.Instance | BindingFlags.NonPublic );
			Assert.IsNotNull( filesField );
			var files = (ConcurrentDictionary<UPath, UPath>)filesField.GetValue( redirect );
			files["/shaders/custom.shader_c"] = redirect.ConvertPathFromInternal( Path.Combine( Path.GetTempPath(), "custom.shader_c" ) );

			var received = new List<string>();
			try
			{
				PackageShaderWarmup.Handler = ( _, paths ) =>
				{
					received.AddRange( paths );
					return true;
				};

				Assert.IsTrue( PackageShaderWarmup.Start( redirect, "custom-handler-pkg" ) );
				Assert.AreEqual( 1, received.Count );
			}
			finally
			{
				// Clear before Dispose so RedirectFileSystem.Dispose does not call native RemoveSymLink.
				files.Clear();
				redirect.Dispose();
			}
		}
		finally
		{
			PackageShaderWarmup.Handler = previousHandler;
			HeadlessProperty.SetValue( null, previousHeadless );
		}
	}

	[TestMethod]
	public void SkinnedModelRendererVoiceSkipsWhenHeadless()
	{
		Assert.IsNotNull( HeadlessProperty );

		var previousHeadless = Application.IsHeadless;

		try
		{
			HeadlessProperty.SetValue( null, true );

			var renderer = (SkinnedModelRenderer)RuntimeHelpers.GetUninitializedObject( typeof( SkinnedModelRenderer ) );

			var handle = renderer.SpeakSound( (SoundEvent)null );
			Assert.AreSame( SoundHandle.Empty, handle );
			Assert.IsNull( renderer.Voice );
			Assert.IsFalse( renderer.VoiceActive );

			Assert.IsNull( renderer.SpeakSound( (SoundFile)null ) );

			renderer.Voice = SoundHandle.Empty;
			Assert.IsNull( renderer.Voice );
			Assert.IsFalse( renderer.VoiceActive );

			// Defense-in-depth: even if _voice were set, UpdateVoice must short-circuit without touching SceneModel.
			var voiceField = typeof( SkinnedModelRenderer ).GetField( "_voice", BindingFlags.Instance | BindingFlags.NonPublic );
			Assert.IsNotNull( voiceField );
			voiceField.SetValue( renderer, SoundHandle.Empty );
			renderer.UpdateVoice();
		}
		finally
		{
			HeadlessProperty.SetValue( null, previousHeadless );
		}
	}

	[TestMethod]
	public void SceneDeformationSystemAndModelRendererSkipOnDedicatedServer()
	{
		var disposablesField = typeof( GameObjectSystem ).GetField( "disposables", BindingFlags.Instance | BindingFlags.NonPublic );
		var volumesField = typeof( SceneDeformationSystem ).GetField( "_volumes", BindingFlags.Instance | BindingFlags.NonPublic );
		var renderersField = typeof( SceneDeformationSystem ).GetField( "_renderers", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( DedicatedProperty );
		Assert.IsNotNull( disposablesField );
		Assert.IsNotNull( volumesField );
		Assert.IsNotNull( renderersField );

		var previousDedicated = Application.IsDedicatedServer;

		try
		{
			DedicatedProperty.SetValue( null, true );

			using var system = new SceneDeformationSystem( null );
			Assert.AreEqual( 0, ((ICollection)disposablesField.GetValue( system )).Count );

			var deformer = (ModelDeformer)RuntimeHelpers.GetUninitializedObject( typeof( ModelDeformer ) );
			var renderer = (ModelRenderer)RuntimeHelpers.GetUninitializedObject( typeof( ModelRenderer ) );

			system.Add( deformer );
			system.Track( renderer );
			Assert.AreEqual( 0, ((HashSet<ModelDeformer>)volumesField.GetValue( system )).Count );
			Assert.AreEqual( 0, ((HashSet<ModelRenderer>)renderersField.GetValue( system )).Count );

			// Direct Update() and ModelRenderer.UpdateDeformations() must short-circuit cleanly.
			system.Update();
			renderer.UpdateDeformations();
		}
		finally
		{
			DedicatedProperty.SetValue( null, previousDedicated );
		}
	}
}
