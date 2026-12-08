using Sandbox.Engine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Opt-in measurements include real TypeLibrary registration, scene component migration and the first update.
	/// Watcher callbacks are dispatched directly to exclude filesystem debounce and background notification races.
	/// Set SBOX_SCRIPT_MEASUREMENTS to an output filename prefix; ordinary test runs skip this workload.
	/// SBOX_SCRIPT_STAGES=1 additionally records nested compiler stages; profiled timings are not baseline timings.
	/// </summary>
	[DataTestMethod, TestCategory( "Slow" )]
	[DataRow( 4, false )]
	[DataRow( 4, true )]
	[DataRow( 16, false )]
	[DataRow( 16, true )]
	public void MeasureScriptStartupAndHotload( int count, bool namedBatch )
	{
		var output = Environment.GetEnvironmentVariable( "SBOX_SCRIPT_MEASUREMENTS" );
		if ( string.IsNullOrWhiteSpace( output ) )
		{
			Assert.Inconclusive( "Set SBOX_SCRIPT_MEASUREMENTS to run engine performance measurements." );
		}

		var sources = new Dictionary<string, string>();
		var revisions = new int[count];
		var expected = new int[count * 2];
		var samples = new List<object>();
		for ( int i = 0; i < count; i++ )
		{
			sources[$"measure/file{i:D2}.csx"] = MeasurementSource( i, 0 );
		}

		scene = new Scene();
		using var scope = scene.Push();
		Measure( "Startup", count, 0 );
		foreach ( int changed in new[] { 1, count } )
		{
			for ( int round = 1; round <= 3; round++ )
			{
				for ( int i = 0; i < changed; i++ )
				{
					sources[$"measure/file{i:D2}.csx"] = MeasurementSource( i, ++revisions[i] );
				}
				Measure( "Edit", changed, round );
			}
		}

		File.WriteAllText( $"{output}-{count}-{namedBatch}.json", JsonSerializer.Serialize( samples, new JsonSerializerOptions { WriteIndented = true } ) );

		void Measure( string operation, int changed, int round )
		{
			// Source generation and disk I/O are excluded from the measured engine publication interval.
			foreach ( var (path, source) in sources.Take( changed ) )
			{
				files.WriteAllText( path, source );
			}
			using var stages = Environment.GetEnvironmentVariable( "SBOX_SCRIPT_STAGES" ) == "1" ? new CompilationStages() : null;
			long allocated = GC.GetAllocatedBytesForCurrentThread();
			long started = Stopwatch.GetTimestamp();
			if ( namedBatch )
			{
				var result = Game.Scripting.LoadFiles( sources );
				Assert.IsTrue( result.Success, string.Join( "; ", result.Diagnostics ) );
			}
			else if ( operation == "Startup" )
			{
				ResourceLoader.LoadAllGameResource( files );
			}
			else
			{
				DispatchResourceChanges( Enumerable.Range( 0, changed ).Select( i => $"measure/file{i:D2}.csx" ).ToArray() );
			}
			double loadMs = Stopwatch.GetElapsedTime( started ).TotalMilliseconds;
			Assert.IsNull( Game.Scripting.LastError, Game.Scripting.LastError?.ToString() );
			Assert.IsFalse( Game.Scripting.RequiresReload );

			stages?.BeginFrame();
			long firstFrame = Stopwatch.GetTimestamp();
			if ( operation == "Startup" )
			{
				reloadRoots = new object[count * 2];
				for ( int i = 0; i < reloadRoots.Length; i++ )
				{
					reloadRoots[i] = scene.CreateObject().Components.Create( Game.TypeLibrary.GetType( $"MeasuredScript{i / 2}_{i % 2}" ) );
				}
			}
			for ( int i = 0; i < reloadRoots.Length; i++ )
			{
				((Component)reloadRoots[i]).InternalUpdate();
			}
			double frameMs = Stopwatch.GetElapsedTime( firstFrame ).TotalMilliseconds;
			long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
			stages?.Dispose();
			for ( int i = 0; i < reloadRoots.Length; i++ )
			{
				expected[i] += 6 + revisions[i / 2];
				var type = Game.TypeLibrary.GetType( $"MeasuredScript{i / 2}_{i % 2}" );
				Assert.AreSame( type.TargetType, reloadRoots[i].GetType() );
				Assert.AreEqual( expected[i], type.GetProperty( "Value" ).GetValue( reloadRoots[i] ), $"{operation}, round {round}, changed {changed}, component {i}" );
			}
			samples.Add( new
			{
				Operation = operation,
				Files = count,
				Changed = changed,
				Round = round,
				NamedBatch = namedBatch,
				LoadMs = loadMs,
				FirstFrameMs = frameMs,
				PauseMs = loadMs + frameMs,
				Bytes = bytes,
				Stages = stages?.Samples
			} );
		}
	}

	/// <summary>
	/// Exercises the installed resource watchers with one deterministic notification, excluding asynchronous filesystem timing.
	/// Real filesystem delivery and owning-context dispatch are covered by the existing watcher integration tests.
	/// </summary>
	private void DispatchResourceChanges( params string[] paths )
	{
		var callback = typeof( FileWatch ).GetMethod( "TriggerCallback", BindingFlags.Instance | BindingFlags.NonPublic );
		var changes = paths.ToList();
		foreach ( var watcher in files.watchers.ToArray() )
		{
			callback.Invoke( watcher, [changes] );
		}
	}

	private static string MeasurementSource( int file, int revision )
	{
		var source = new StringBuilder();
		for ( int item = 0; item < 2; item++ )
		{
			source.AppendLine( $"class MeasuredScript{file}_{item} : Component {{ [Property] public int Value {{ get; set; }} " +
				$"protected override void OnUpdate() {{ Value += Step0() + Step1() + Step2() + {revision}; }}" );
			for ( int method = 0; method < 3; method++ )
			{
				source.AppendLine( $"int Step{method}() {{ return {method + 1}; }}" );
			}
			source.AppendLine( "}" );
		}
		return source.ToString();
	}

	/// <summary>
	/// Measures loading an 800-file s&amp;box component addon (cold and warm fresh loads, single-file body edit,
	/// first-frame spawn/tick, and 128 warmed ticks) with full TypeLibrary registration and SourceLocation metadata.
	/// </summary>
	[DataTestMethod, TestCategory( "Slow" )]
	[DataRow( 800 )]
	public void MeasureLargeAddonStartup( int count )
	{
		var output = Environment.GetEnvironmentVariable( "SBOX_SCRIPT_MEASUREMENTS" );
		if ( string.IsNullOrWhiteSpace( output ) )
		{
			Assert.Inconclusive( "Set SBOX_SCRIPT_MEASUREMENTS to run engine performance measurements." );
		}

		var sources = new Dictionary<string, string>( count, StringComparer.Ordinal );
		for ( int i = 0; i < count; i++ )
		{
			sources[$"addon/comp_{i:D4}.csx"] = $$"""
				using Sandbox;

				/// <summary>
				/// Simulated addon component {{i}}.
				/// </summary>
				public sealed class AddonComponent{{i}} : Component
				{
					/// <summary>
					/// Accumulated tick value.
					/// </summary>
					[Property] public float Score { get; set; }
					[Property] public Vector3 Offset { get; set; } = new Vector3( 1f, 2f, 3f );
					private int ticks;

					/// <summary>
					/// Advances component state by one step.
					/// </summary>
					protected override void OnUpdate()
					{
						ticks++;
						Score += ComputeDelta( ticks );
					}

					private float ComputeDelta( int step )
					{
						var v = Offset * (step * 0.01f);
						return v.x + v.y + v.z + {{i % 7}};
					}
				}
				""";
		}

		object RunPass( string label )
		{
			scene = new Scene();
			using var scope = scene.Push();
			using var stages = Environment.GetEnvironmentVariable( "SBOX_SCRIPT_STAGES" ) == "1" ? new CompilationStages() : null;
			long allocBefore = GC.GetAllocatedBytesForCurrentThread();
			long loadStart = Stopwatch.GetTimestamp();
			var result = Game.Scripting.LoadFiles( sources );
			double loadMs = Stopwatch.GetElapsedTime( loadStart ).TotalMilliseconds;
			Assert.IsTrue( result.Success, string.Join( "; ", result.Diagnostics ) );
			Assert.IsFalse( result.RequiresReload );
			long loadBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

			stages?.BeginFrame();
			long spawnStart = Stopwatch.GetTimestamp();
			var compType = Game.TypeLibrary.GetType( "AddonComponent0" );
			Assert.IsNotNull( compType );
			var comp = (Component)scene.CreateObject().Components.Create( compType );
			double spawnMs = Stopwatch.GetElapsedTime( spawnStart ).TotalMilliseconds;

			long firstTickStart = Stopwatch.GetTimestamp();
			comp.InternalUpdate();
			double firstTickMs = Stopwatch.GetElapsedTime( firstTickStart ).TotalMilliseconds;

			double maxWarmedMs = 0;
			long lastTickBytes = 0;
			for ( int t = 0; t < 128; t++ )
			{
				long tb = GC.GetAllocatedBytesForCurrentThread();
				long ts = Stopwatch.GetTimestamp();
				comp.InternalUpdate();
				maxWarmedMs = Math.Max( maxWarmedMs, Stopwatch.GetElapsedTime( ts ).TotalMilliseconds );
				lastTickBytes = GC.GetAllocatedBytesForCurrentThread() - tb;
			}

			long editStart = Stopwatch.GetTimestamp();
			var edited = new Dictionary<string, string>( sources, StringComparer.Ordinal );
			edited["addon/comp_0000.csx"] = sources["addon/comp_0000.csx"].Replace( "ticks++;", "ticks += 2;" );
			var editResult = Game.Scripting.LoadFiles( edited );
			double bodyEditMs = Stopwatch.GetElapsedTime( editStart ).TotalMilliseconds;
			Assert.IsTrue( editResult.Success, string.Join( "; ", editResult.Diagnostics ) );

			comp.GameObject.Destroy();
			stages?.Dispose();

			return new
			{
				Label = label,
				Files = count,
				LoadMs = loadMs,
				LoadBytes = loadBytes,
				SpawnMs = spawnMs,
				FirstTickMs = firstTickMs,
				WarmedMaxTickMs = maxWarmedMs,
				LastTickBytes = lastTickBytes,
				BodyEditMs = bodyEditMs,
				Stages = stages?.Samples
			};
		}

		var cold = RunPass( "Cold" );
		// Recreate the game context so Warm measures a clean fresh 800-file addon startup.
		Cleanup();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Initialize();
		var warm = RunPass( "Warm" );

		File.WriteAllText( $"{output}-addon-{count}.json", JsonSerializer.Serialize( new { Cold = cold, Warm = warm }, new JsonSerializerOptions { WriteIndented = true } ) );
	}

	/// <summary>
	/// Compares sequential per-addon loading against batched startup loading across two 800-file
	/// multi-addon layouts: 25 small addons (32 files each) and 1 large addon (400 files) + 10 small addons (40 files each).
	/// </summary>
	[TestMethod, TestCategory( "Slow" )]
	public void MeasureMultiAddonStartup()
	{
		var output = Environment.GetEnvironmentVariable( "SBOX_SCRIPT_MEASUREMENTS" );
		if ( string.IsNullOrWhiteSpace( output ) )
		{
			Assert.Inconclusive( "Set SBOX_SCRIPT_MEASUREMENTS to run engine performance measurements." );
		}

		var previousSystem = Networking.System;
		var previousGame = Application.GameIdent;

		object MeasureScenario( string name, int[] addonFileCounts )
		{
			var folders = new Dictionary<ulong, string>( addonFileCounts.Length );
			var queryItems = new Storage.QueryItem[addonFileCounts.Length];
			var meta = Json.Serialize( new WorkshopItemMetaData { TypeName = "addon", Meta = "{\"ParentPackage\":\"org.game\"}" } );
			int globalIndex = 0;

			try
			{
				for ( int a = 0; a < addonFileCounts.Length; a++ )
				{
					ulong id = 90000UL + (ulong)a;
					var folder = Directory.CreateTempSubdirectory( $"sbox-bench-addon-{a}-" ).FullName;
					File.WriteAllText( Path.Combine( folder, "metadata.json" ), meta );
					for ( int f = 0; f < addonFileCounts[a]; f++ )
					{
						int idx = globalIndex++;
						File.WriteAllText( Path.Combine( folder, $"addon{a:D2}_comp_{idx:D4}.csx" ), $$"""
							using Sandbox;

							/// <summary>
							/// Multi-addon component {{idx}} in addon {{a}}.
							/// </summary>
							public sealed class MultiAddonComponent{{idx}} : Component
							{
								[Property] public float Score { get; set; }
								[Property] public Vector3 Offset { get; set; } = new Vector3( 1f, 2f, 3f );
								private int ticks;

								protected override void OnUpdate()
								{
									ticks++;
									Score += Offset.x + ticks;
								}
							}
							""" );
					}
					folders[id] = folder;
					queryItems[a] = new Storage.QueryItem { Id = id, Title = $"Addon {a}" };
				}

				object RunMode( bool batched )
				{
					Cleanup();
					GC.Collect();
					GC.WaitForPendingFinalizers();
					GC.Collect();
					Initialize();

					Networking.System = null;
					Application.GameIdent = "org.game";
					var mounted = new AggregateFileSystem();
					mounted.Mount( files );
					context.FileMount = mounted;

					int assemblyPublications = 0;
					int hotloadSwaps = 0;
					var innerReplace = context.ReplaceScriptAssembly;
					context.ReplaceScriptAssembly = ( prev, incoming ) =>
					{
						if ( incoming is not null ) assemblyPublications++;
						if ( prev.Length > 0 && incoming is not null )
						{
							hotloadSwaps++;
						}
						return innerReplace( prev, incoming );
					};

					var items = new WorkshopItems( ( id, token ) => WorkshopFileSystem.OpenInstalledAsync( id, folders[id], token ) );
					try
					{
						long allocBefore = GC.GetAllocatedBytesForCurrentThread();
						long start = Stopwatch.GetTimestamp();
						Sandbox.Tasks.AsyncPump.RunSynchronously( async () =>
						{
							if ( batched )
							{
								await items.LoadAddonsAsync( queryItems, default );
							}
							else
							{
								for ( int i = 0; i < queryItems.Length; i++ )
								{
									await items.LoadAsync( queryItems[i].Id, "addon", default );
								}
							}
						} );
						double loadMs = Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
						long loadBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

						Assert.IsNotNull( Game.TypeLibrary.GetType( "MultiAddonComponent0" ) );
						Assert.IsNotNull( Game.TypeLibrary.GetType( $"MultiAddonComponent{globalIndex - 1}" ) );

						return new
						{
							Mode = batched ? "Batched" : "Sequential",
							Addons = addonFileCounts.Length,
							TotalFiles = globalIndex,
							LoadMs = loadMs,
							LoadBytes = loadBytes,
							AssemblyPublications = assemblyPublications,
							HotloadSwaps = hotloadSwaps
						};
					}
					finally
					{
						items.Clear();
						context.FileMount = files;
						mounted.Dispose();
					}
				}

				// Prime JIT once before measuring Sequential vs Batched on clean fresh contexts.
				_ = RunMode( batched: true );
				var sequential = RunMode( batched: false );
				var batched = RunMode( batched: true );
				return new { Scenario = name, Sequential = sequential, Batched = batched };
			}
			finally
			{
				foreach ( var folder in folders.Values )
				{
					Directory.Delete( folder, true );
				}
			}
		}

		try
		{
			var manySmall = MeasureScenario( "25x32 (800 files, all small addons)", Enumerable.Repeat( 32, 25 ).ToArray() );
			var bigPlusSmall = MeasureScenario( "1x400 + 10x40 (800 files, large + small addons)", [400, .. Enumerable.Repeat( 40, 10 )] );
			File.WriteAllText( $"{output}-multi-addon.json", JsonSerializer.Serialize( new[] { manySmall, bigPlusSmall }, new JsonSerializerOptions { WriteIndented = true } ) );
		}
		finally
		{
			Networking.System = previousSystem;
			Application.GameIdent = previousGame;
		}
	}
}
