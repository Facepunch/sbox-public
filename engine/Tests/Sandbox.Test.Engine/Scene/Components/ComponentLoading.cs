using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;

namespace SceneTests.Components;

/// <summary>
/// Cloning invokes each component's load callback, including callbacks that finish after the clone returns.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ComponentLoadingTest : SceneTest
{
	/// <summary>
	/// An immediate or deferred addon failure is reported once with its original exception.
	/// The component remains eligible to start.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void FailedLoadReportsOriginalException( bool failImmediately )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var source = scene.CreateObject();
		source.Components.Create<LoadProbe>().FailImmediately = failImmediately;
		var errors = new List<LogEvent>();

		void OnLog( LogEvent entry )
		{
			if ( entry.Exception is UnauthorizedAccessException )
				errors.Add( entry );
		}

		Logging.OnEmitted += OnLog;
		try
		{
			var clone = source.Clone();
			var probe = clone.Components.Get<LoadProbe>();

			if ( !failImmediately )
				probe.Completion.SetException( probe.Failure );

			Assert.AreEqual( 1, errors.Count );
			Assert.AreSame( probe.Failure, errors[0].Exception );
			StringAssert.Contains( errors[0].Message, nameof( LoadProbe ) );
			Assert.IsFalse( clone.Flags.Contains( GameObjectFlags.Loading ) );

			scene.RunPendingStarts();
			Assert.IsTrue( probe.Active && probe.StartCalled );
		}
		finally
		{
			Logging.OnEmitted -= OnLog;
			scene.Destroy();
		}
	}

	/// <summary>
	/// A successful sibling cannot clear the object's loading state early. The last load must
	/// still release that state when its component was removed while awaiting completion.
	/// </summary>
	[TestMethod]
	public void SiblingAndRemovedComponentFinishIndependently()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var source = scene.CreateObject();
		source.Components.Create<LoadProbe>();
		source.Components.Create<LoadProbe>();

		var clone = source.Clone();
		var probes = clone.Components.GetAll<LoadProbe>().ToArray();
		probes[0].Completion.SetResult();
		Assert.IsTrue( clone.Flags.Contains( GameObjectFlags.Loading ) );

		probes[1].Destroy();
		probes[1].Completion.SetCanceled();
		Assert.IsFalse( clone.Flags.Contains( GameObjectFlags.Loading ) );
		scene.RunPendingStarts();
		Assert.IsTrue( probes[0].StartCalled );
		Assert.IsFalse( probes[1].IsValid );
		scene.Destroy();
	}

	/// <summary>
	/// Loading a scene file into an editor scene only calls OnLoad on ExecuteInEditor components,
	/// while a runtime scene calls it once on every component.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void OnLoadRespectsExecuteInEditorWhenLoadingSceneFile( bool editor )
	{
		SceneFile file;
		var source = new Scene();
		try
		{
			using var sourceScope = source.Push();
			var go = source.CreateObject();
			go.Components.Create<PlainOnLoadCounter>();
			go.Components.Create<EditorOnLoadCounter>();
			file = source.CreateSceneFile();
		}
		finally
		{
			source.Destroy();
		}

		var loaded = editor ? Scene.CreateEditorScene() : new Scene();
		try
		{
			using var loadedScope = loaded.Push();
			Assert.IsTrue( loaded.Load( file ) );

			var plain = loaded.GetAllComponents<PlainOnLoadCounter>().Single();
			var inEditor = loaded.GetAllComponents<EditorOnLoadCounter>().Single();

			Assert.AreEqual( editor ? 0 : 1, plain.LoadCalls );
			Assert.AreEqual( 1, inEditor.LoadCalls );
		}
		finally
		{
			loaded.Destroy();
		}
	}

	private const string InnerLoadPrefabPath = "___load_probe_inner.prefab";
	private const string OuterLoadPrefabPath = "___load_probe_outer.prefab";

	/// <summary>
	/// Loading a scene that places a prefab nesting another prefab builds both cached prefab templates.
	/// Only the placed instance's components load; the templates never run, so they must not load too.
	/// </summary>
	[TestMethod]
	public void SceneLoadRunsNestedPrefabLoadOnlyOnInstance()
	{
		using var inner = SceneTests.Helpers.RegisterPrefabFromJson( InnerLoadPrefabPath, """
		{
			"__guid": "5c0ad1e0-0001-4b01-8001-000000000001",
			"__version": 2,
			"Flags": 0,
			"Name": "InnerRoot",
			"Enabled": true,
			"Components": [
				{
					"__type": "LoadProbe",
					"__guid": "5c0ad1e0-0001-4b01-8001-000000000002",
					"__enabled": true
				}
			],
			"Children": []
		}
		""" );

		using var outer = SceneTests.Helpers.RegisterPrefabFromJson( OuterLoadPrefabPath, $$"""
		{
			"__guid": "5c0ad1e0-0002-4b02-8002-000000000001",
			"__version": 2,
			"Flags": 0,
			"Name": "OuterRoot",
			"Enabled": true,
			"Components": [
				{
					"__type": "LoadProbe",
					"__guid": "5c0ad1e0-0002-4b02-8002-000000000002",
					"__enabled": true
				}
			],
			"Children": [
				{
					"__guid": "5c0ad1e0-0002-4b02-8002-000000000003",
					"__version": 2,
					"__Prefab": "{{InnerLoadPrefabPath}}",
					"__PrefabInstancePatch": {
						"AddedObjects": [],
						"RemovedObjects": [],
						"PropertyOverrides": [],
						"MovedObjects": []
					},
					"__PrefabIdToInstanceId": {
						"5c0ad1e0-0001-4b01-8001-000000000001": "5c0ad1e0-0002-4b02-8002-000000000003",
						"5c0ad1e0-0001-4b01-8001-000000000002": "5c0ad1e0-0002-4b02-8002-000000000004"
					}
				}
			]
		}
		""" );

		// Record every load callback that runs while the level loads, before anything else can build templates
		var loadLog = new List<(string Name, Scene Scene)>();
		LoadProbe.LoadLog = loadLog;
		Scene scene;
		try
		{
			scene = SceneTests.Helpers.LoadSceneFromJson( "___load_probe_level.scene", $$"""
			{
				"__guid": "5c0ad1e0-0003-4b03-8003-000000000001",
				"__version": 2,
				"__Prefab": "{{OuterLoadPrefabPath}}",
				"__PrefabInstancePatch": {
					"AddedObjects": [],
					"RemovedObjects": [],
					"PropertyOverrides": [],
					"MovedObjects": []
				},
				"__PrefabIdToInstanceId": {}
			}
			""" );
		}
		finally
		{
			LoadProbe.LoadLog = null;
		}
		using var scope = scene.Push();

		// Asserted before any prefab lookup below, so only the level load can have built and loaded templates
		var templateLoadsDuringSceneLoad = loadLog.Where( x => x.Scene is PrefabScene ).Select( x => x.Name ).ToArray();
		var instanceLoadsDuringSceneLoad = loadLog.Count( x => x.Scene == scene );

		var innerTemplate = SceneUtility.GetPrefabScene( ResourceLibrary.Get<PrefabFile>( InnerLoadPrefabPath ) );
		var outerTemplate = SceneUtility.GetPrefabScene( ResourceLibrary.Get<PrefabFile>( OuterLoadPrefabPath ) );

		var instanceProbes = scene.Components.GetAll<LoadProbe>( FindMode.EverythingInSelfAndDescendants ).ToArray();
		var templateProbes = innerTemplate.Components.GetAll<LoadProbe>( FindMode.EverythingInSelfAndDescendants )
			.Concat( outerTemplate.Components.GetAll<LoadProbe>( FindMode.EverythingInSelfAndDescendants ) )
			.ToArray();

		try
		{
			// Loading the level ran load callbacks only on the placed instance, never on the templates it built
			Assert.AreEqual( 0, templateLoadsDuringSceneLoad.Length,
				$"Prefab templates loaded during scene load: {string.Join( ", ", templateLoadsDuringSceneLoad )}" );
			Assert.AreEqual( 2, instanceLoadsDuringSceneLoad );

			// The outer root and its nested inner root each load exactly once
			Assert.AreEqual( 2, instanceProbes.Length );
			foreach ( var probe in instanceProbes )
				Assert.AreEqual( 1, probe.LoadCount, $"{probe.GameObject.Name} should load once" );

			// Inner template, outer template and the outer template's nested copy of inner
			Assert.AreEqual( 3, templateProbes.Length );
			foreach ( var probe in templateProbes )
				Assert.AreEqual( 0, probe.LoadCount, $"Prefab template {probe.GameObject.Name} should not load" );
		}
		finally
		{
			foreach ( var probe in instanceProbes.Concat( templateProbes ) )
				probe.Completion.TrySetResult();

			scene.Destroy();
		}
	}
}

/// <summary>
/// Provides a controllable load for a cloned component.
/// </summary>
public sealed class LoadProbe : Component
{
	/// <summary>
	/// Return an already-faulted task when the clone begins loading.
	/// </summary>
	[Property] public bool FailImmediately { get; set; }

	internal TaskCompletionSource Completion { get; } = new();
	internal UnauthorizedAccessException Failure { get; } = new( "Rejected probe load" );

	/// <summary>
	/// How many times this component's load callback has run.
	/// </summary>
	internal int LoadCount { get; private set; }

	/// <summary>
	/// When set, every load callback records its object's name and the scene it ran in.
	/// </summary>
	internal static List<(string Name, Scene Scene)> LoadLog { get; set; }

	protected override Task OnLoad()
	{
		LoadCount++;
		LoadLog?.Add( (GameObject.Name, Scene) );
		return FailImmediately ? System.Threading.Tasks.Task.FromException( Failure ) : Completion.Task;
	}
}

/// <summary>
/// Counts OnLoad calls.
/// </summary>
public abstract class OnLoadCounter : Component
{
	public int LoadCalls;

	protected override Task OnLoad()
	{
		LoadCalls++;
		return base.OnLoad();
	}
}

/// <summary>
/// Load counter without ExecuteInEditor - editor scenes shouldn't load it.
/// </summary>
public sealed class PlainOnLoadCounter : OnLoadCounter
{
}

/// <summary>
/// Load counter that opts into running in the editor.
/// </summary>
public sealed class EditorOnLoadCounter : OnLoadCounter, Component.ExecuteInEditor
{
}
