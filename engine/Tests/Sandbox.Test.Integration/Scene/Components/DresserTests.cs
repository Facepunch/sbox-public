namespace SceneTests.Components;

/// <summary>
/// Checks that a Dresser owns one body's appearance and releases its generated state.
/// </summary>
[TestClass]
public class DresserTests
{
	private static SkinnedModelRenderer CreateBody( Scene scene )
	{
		var body = scene.CreateObject().AddComponent<SkinnedModelRenderer>( false );
		body.Model = Model.Load( "models/citizen_human/human.vmdl" );
		Assert.IsFalse( body.Model.IsError, "The Human model must load for dressing tests" );
		body.Enabled = true;
		return body;
	}

	private static GameObject LegacyDeforms( SkinnedModelRenderer body ) =>
		body.GameObject.Children.SingleOrDefault( x => !x.IsDestroyed && x.Name == "citizen_deforms" );

	/// <summary>
	/// Legacy deformation APIs do not create a Dresser, retain writes or add deformation objects.
	/// </summary>
	[TestMethod]
	public void LegacyDeformsHaveNoEffect()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var outfit = new ClothingContainer { NeckSize = 1, WaistSize = 1, ChestSize = 1, HeadShape = 1, NoseSize = 1, ChinSize = 1 };

#pragma warning disable CS0618 // Exercise the compatibility stubs.
		Assert.IsNull( outfit.ApplyDeforms( body ) );
		Assert.IsNull( Dresser.Find( body ) );

		var dresser = Dresser.GetOrCreate( body );
		dresser.NeckSize = 1;
		dresser.WaistSize = 1;
		dresser.ChestSize = 1;
		dresser.HeadShape = 1;
		dresser.NoseSize = 1;
		dresser.ChinSize = 1;
		CollectionAssert.AreEqual( new[] { 0f, 0.5f, 0.5f, 0.5f, 0f, 0f },
			new[] { dresser.NeckSize, dresser.WaistSize, dresser.ChestSize, dresser.HeadShape, dresser.NoseSize, dresser.ChinSize } );

		dresser.UpdateAppearance( outfit );
		CollectionAssert.AreEqual( new[] { 0f, 0.5f, 0.5f, 0.5f, 0f, 0f },
			new[] { dresser.NeckSize, dresser.WaistSize, dresser.ChestSize, dresser.HeadShape, dresser.NoseSize, dresser.ChinSize } );
#pragma warning restore CS0618

		Assert.IsFalse( body.GetComponentsInChildren<ModelDeformer>( true ).Any() );
	}

	/// <summary>
	/// Explicit outfit requests remain supported on remote bodies through both public APIs.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( false, true )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public async Task ExplicitOutfitsApplyToProxies( bool useLegacyApi, bool asynchronous )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var connections = new ClientAndHost( Game.TypeLibrary );
		connections.BecomeClient();

		var body = CreateBody( scene );
		body.GameObject.NetworkSpawn( connections.Host );
		Assert.IsTrue( body.IsProxy );

		var outfit = new ClothingContainer { Age = 0.8f };
		outfit.Add( new Clothing { HumanAltModel = "models/citizen_human/human.vmdl" } );

		if ( useLegacyApi )
		{
#pragma warning disable CS0618 // Exercise the compatibility entry points.
			if ( asynchronous )
			{
				await outfit.ApplyAsync( body, default );
			}
			else
			{
				outfit.Apply( body );
			}
#pragma warning restore CS0618
		}
		else
		{
			var dresser = Dresser.GetOrCreate( body );
			dresser.UpdateAppearance( outfit );

			if ( asynchronous )
			{
				await dresser.ApplyAsync( outfit );
			}
			else
			{
				dresser.Apply( outfit );
			}
		}

		Assert.AreEqual( 1, body.GameObject.Children.Count( x => !x.IsDestroyed && x.Tags.Has( "clothing" ) ) );
		Assert.AreEqual( 0.8f, body.Attributes.GetFloat( "skin_age" ) );
	}

	/// <summary>
	/// Resetting an independently dressed body must not initialize a Dresser or overwrite appearance.
	/// </summary>
	[TestMethod]
	public void LegacyResetDoesNotCreateDresser()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		body.Attributes.Set( "skin_age", 0.9f );
		body.Attributes.Set( "skin_tint", 0.7f );
		var clothing = scene.CreateObject();
		clothing.Parent = body.GameObject;
		clothing.Tags.Add( "clothing" );

#pragma warning disable CS0618 // Exercise the compatibility entry point.
		new ClothingContainer().Reset( body );
#pragma warning restore CS0618
		scene.ProcessDeletes();

		Assert.IsTrue( clothing.IsDestroyed );
		Assert.IsNull( Dresser.Find( body ) );
		Assert.IsFalse( body.GameObject.Children.Any( x => x.Name == "citizen_deforms" ) );
		Assert.AreEqual( 0.9f, body.Attributes.GetFloat( "skin_age" ) );
		Assert.AreEqual( 0.7f, body.Attributes.GetFloat( "skin_tint" ) );
	}

	/// <summary>
	/// An inactive Human body's existing Dresser and appearance survive a clothing reset.
	/// </summary>
	[TestMethod]
	public void LegacyResetPreservesExistingAppearance()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var dresser = Dresser.GetOrCreate( body );
		var outfit = new ClothingContainer { Age = 0.9f, NeckSize = 0.8f, EyeColor = 0.7f };
		outfit.Add( new Clothing { HumanAltModel = "models/citizen_human/human.vmdl" } );
		dresser.UpdateAppearance( outfit );
		dresser.Apply( outfit );
		Assert.IsNull( LegacyDeforms( body ), "Human bodies must not create Citizen deformation prefabs" );
		body.GameObject.Enabled = false;

#pragma warning disable CS0618 // Exercise the compatibility entry point.
		outfit.Reset( body );
#pragma warning restore CS0618
		scene.ProcessDeletes();

		Assert.AreSame( dresser, Dresser.Find( body ) );
		Assert.IsNull( LegacyDeforms( body ), "Human appearance updates must not create Citizen deformation prefabs" );
		Assert.IsFalse( body.GameObject.Children.Any( x => x.Tags.Has( "clothing" ) ) );
		Assert.AreEqual( 0.9f, body.Attributes.GetFloat( "skin_age" ) );
		Assert.AreEqual( 0.7f, dresser.EyeColor );
	}

	/// <summary>
	/// The inspector's Apply Clothing button is enabled and dresses every selected body. The inspector wraps
	/// components in a MultiSerializedObject even when only one is selected.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void InspectorApplyClothingButtonDressesSelection( int selected )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var bodies = Enumerable.Range( 0, selected ).Select( _ => CreateBody( scene ) ).ToArray();
		var selection = new MultiSerializedObject();

		foreach ( var body in bodies )
		{
			var dresser = Dresser.GetOrCreate( body );
			dresser.Clothing.Add( new ClothingContainer.ClothingEntry( new Clothing { HumanAltModel = "models/citizen_human/human.vmdl" } ) );
			selection.Add( Game.TypeLibrary.GetSerializedObject( dresser ) );
		}

		selection.Rebuild();

		var button = selection.SingleOrDefault( x => x.IsMethod && x.Name == nameof( Dresser.Apply ) && x.HasAttribute<ButtonAttribute>() );
		Assert.IsNotNull( button, "The inspector must show one Apply Clothing button" );
		Assert.IsNull( button.RequiredParameterName, "A required parameter greys out the Apply Clothing button" );

		// The button invokes each selected component's method when clicked.
		foreach ( var method in button.MultipleProperties )
		{
			method.Invoke();
		}

		foreach ( var body in bodies )
		{
			Assert.AreEqual( 1, body.GameObject.Children.Count( x => !x.IsDestroyed && x.Tags.Has( "clothing" ) ) );
		}
	}

	/// <summary>
	/// The hidden preview body must reuse its component rather than accumulating Dressers.
	/// </summary>
	[TestMethod]
	public void ReusesDresserOnInactiveBody()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		body.GameObject.Enabled = false;

		var dresser = Dresser.GetOrCreate( body );
		Assert.AreSame( dresser, Dresser.GetOrCreate( body ) );
		Assert.AreEqual( 1, body.GetComponents<Dresser>( true ).Count() );
	}

	/// <summary>
	/// Human appearance edits retain clothing renderers and update their values without Citizen deforms.
	/// </summary>
	[TestMethod]
	public void AppearanceEditsPreserveOutfitObjects()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var dresser = Dresser.GetOrCreate( body );
		var outfit = new ClothingContainer();
		var item = new Clothing
		{
			HumanAltModel = "models/citizen_human/human.vmdl",
			AllowTintSelect = true,
			TintSelection = new Gradient( new Gradient.ColorFrame( 0, Color.Red ), new Gradient.ColorFrame( 1, Color.Blue ) )
		};
		var entry = outfit.Add( item );
		dresser.UpdateAppearance( outfit );
		dresser.Apply( outfit );
		var clothing = body.GameObject.Children.Single( x => !x.IsDestroyed && x.Tags.Has( "clothing" ) );
		Assert.IsNull( LegacyDeforms( body ), "Human bodies must not create Citizen deformation prefabs" );

		outfit.Age = 0.8f;
		outfit.Height = 0.9f;
		outfit.NeckSize = 0.7f;
		outfit.EyeColor = 0.65f;
		entry.Tint = 1;
		dresser.UpdateAppearance( outfit );

		Assert.IsNull( LegacyDeforms( body ), "Human appearance updates must not create Citizen deformation prefabs" );
		Assert.AreSame( clothing, body.GameObject.Children.Single( x => !x.IsDestroyed && x.Tags.Has( "clothing" ) ) );
		Assert.AreEqual( 0.8f, body.Attributes.GetFloat( "skin_age" ) );
		Assert.AreEqual( Color.Blue, clothing.GetComponent<SkinnedModelRenderer>().Tint );
		Assert.AreEqual( 0.65f, dresser.EyeColor );
	}

	/// <summary>
	/// Outfit application uses current appearance even if the supplied outfit has older values.
	/// </summary>
	[TestMethod]
	public async Task OutfitDoesNotImportStaleAppearance()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var dresser = Dresser.GetOrCreate( body );
		dresser.UpdateAppearance( new ClothingContainer { EyeColor = 0.8f, NeckSize = 0.9f, Age = 0.7f } );

		await dresser.ApplyAsync( new ClothingContainer { EyeColor = 0.1f, NeckSize = 0.2f, Age = 0.3f } );

		Assert.AreEqual( 0.8f, dresser.EyeColor );
		Assert.AreEqual( 0.7f, body.Attributes.GetFloat( "skin_age" ) );
		Assert.IsFalse( dresser.IsDressing );
	}

	/// <summary>
	/// Retargeting transfers the model callback to the new Human body while retaining live values.
	/// </summary>
	[TestMethod]
	public void RetargetingReleasesPreviousBody()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var first = CreateBody( scene );
		var second = CreateBody( scene );
		var dresser = Dresser.GetOrCreate( first );
		dresser.EyeColor = 0.8f;
		Assert.IsTrue( first.ModelChanged?.GetInvocationList().Any( x => x.Target == dresser ) ?? false );

		dresser.BodyTarget = second;
		scene.ProcessDeletes();

		Assert.IsNull( LegacyDeforms( first ) );
		Assert.IsFalse( first.ModelChanged?.GetInvocationList().Any( x => x.Target == dresser ) ?? false );
		Assert.IsTrue( second.ModelChanged?.GetInvocationList().Any( x => x.Target == dresser ) ?? false );
		Assert.IsNull( LegacyDeforms( second ), "Retargeting to Human must not create Citizen deformation prefabs" );
		Assert.AreEqual( 0.8f, dresser.EyeColor );
	}

	/// <summary>
	/// Destroying the Dresser releases its model callback while the Human body remains alive.
	/// </summary>
	[TestMethod]
	public void DestructionReleasesBodyCallback()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var dresser = Dresser.GetOrCreate( body );
		Assert.IsTrue( body.ModelChanged?.GetInvocationList().Any( x => x.Target == dresser ) ?? false );
		Assert.IsNull( LegacyDeforms( body ), "Human bodies must not create Citizen deformation prefabs" );

		dresser.Destroy();
		scene.ProcessDeletes();

		Assert.IsTrue( body.IsValid() );
		Assert.IsNull( LegacyDeforms( body ) );
		Assert.IsFalse( body.ModelChanged?.GetInvocationList().Any( x => x.Target == dresser ) ?? false );
	}

	/// <summary>
	/// An authored deformation child on a Human body must survive destruction of the Dresser.
	/// </summary>
	[TestMethod]
	public void AuthoredDeformsAreNotDestroyed()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var authored = scene.CreateObject();
		authored.Name = "citizen_deforms";
		authored.Parent = body.GameObject;
		var dresser = Dresser.GetOrCreate( body );

		dresser.Destroy();
		scene.ProcessDeletes();

		Assert.IsFalse( authored.IsDestroyed );
	}

	/// <summary>
	/// Legacy container entry points delegate to the same Dresser and remain callable.
	/// </summary>
	[TestMethod]
	public async Task LegacyContainerMethodsReuseTheDresser()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var body = CreateBody( scene );
		var outfit = new ClothingContainer { EyeColor = 0.8f, NeckSize = 0.7f, Height = 2, Age = 2 };

#pragma warning disable CS0618 // Exercise the compatibility entry points.
		outfit.Apply( body );
		var dresser = Dresser.GetOrCreate( body );
		Assert.IsNull( LegacyDeforms( body ), "Human bodies must not create Citizen deformation prefabs" );
		await outfit.ApplyAsync( body, default );
		Assert.IsNull( outfit.ApplyDeforms( body ), "The legacy deformation API must leave Human bodies unchanged" );
		outfit.ApplyEyes( body );
		var cancelled = outfit.ApplyAsync( body, new System.Threading.CancellationToken( true ) );
		Assert.IsTrue( cancelled.IsCanceled, "Cancellation should return a cancelled task, not throw synchronously." );
#pragma warning restore CS0618

		Assert.AreSame( dresser, Dresser.GetOrCreate( body ) );
		Assert.AreEqual( 1, body.GetComponents<Dresser>( true ).Count() );
		Assert.AreEqual( 0.8f, dresser.EyeColor );
#pragma warning disable CS0618
		Assert.AreEqual( 0.5f, dresser.ManualHeight );
		Assert.IsFalse( dresser.ApplyHeightScale );
#pragma warning restore CS0618
		Assert.AreEqual( 1f, dresser.ManualAge );
	}

	static SkinnedModelRenderer Wear( SkinnedModelRenderer target, string model, bool alwaysUpdate )
	{
		var go = new GameObject( target.GameObject, true, model );
		var renderer = go.Components.Create<SkinnedModelRenderer>( false );
		renderer.Model = Model.Load( model );
		Assert.IsFalse( renderer.Model.IsError, model );
		renderer.BoneMergeTarget = target;
		renderer.AlwaysUpdateOwnAnimation = alwaysUpdate;
		renderer.Enabled = true;
		return renderer;
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MergedBonesRetainThePreviousPose( bool alwaysUpdate )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var body = CreateBody( scene );
			body.UseAnimGraph = false;
			body.WorldPosition = Vector3.Forward * 500;
			var hair = Wear( body, "models/citizen_clothes/hair/hair_shortscruffy/models/hair_shortscruffy_m_human.vmdl", alwaysUpdate );
			hair.GameObject.SetParent( null, false );
			hair.WorldPosition = Vector3.Zero;

			scene.GameTick( 0.02 );
			var previous = hair.BoneWorldTransforms[0];
			body.WorldPosition += Vector3.Forward * 12;
			scene.GameTick( 0.02 );

			Assert.AreEqual( !alwaysUpdate, hair.SkipsOwnAnimationUpdate );
			Assert.AreEqual( previous, hair.PreviousBoneWorldTransforms[0] );
			var velocity = (hair.BoneWorldTransforms[0].Position - previous.Position) / 0.02f;
			Assert.IsTrue( velocity.Length > 500 );
			Assert.IsTrue( velocity.Distance( hair.GetBoneVelocity( 0 ).Linear ) < 0.1f );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void SleepingHairWakesWhenItsWearerMoves()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var body = CreateBody( scene );
			body.UseAnimGraph = false;
			body.PlaybackRate = 0;
			var hair = Wear( body, "models/citizen_clothes/hair/hair_longbob/models/hair_longbob_m_human.vmdl", false );
			Assert.IsNotNull( hair.Physics );

			for ( int i = 0; i < 250 && !hair.Physics.IsSleeping; i++ )
				scene.GameTick( 0.02 );

			Assert.IsTrue( hair.Physics.IsSleeping );
			body.WorldPosition += Vector3.Forward * 12;
			for ( int i = 0; i < 5 && hair.Physics.IsSleeping; i++ )
				scene.GameTick( 0.02 );

			Assert.IsFalse( hair.Physics.IsSleeping );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Clothing whose bones and morphs all come from its merge target skips its own animation update, and poses exactly as
	/// it does with the update; clothing with bones of its own (here a jumper merged onto hair) keeps the update.
	/// </summary>
	[TestMethod]
	public void MergedClothingSkipsItsOwnUpdate()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		const string hair = "models/citizen_clothes/hair/hair_shortscruffy/models/hair_shortscruffy_m_human.vmdl";
		const string jumper = "models/citizen_clothes/jumper/loose_jumper/models/loose_jumper_goalie_m_human.vmdl";

		var clothes = new System.Collections.Generic.List<SkinnedModelRenderer>[2];
		for ( int side = 0; side < 2; side++ )
		{
			var body = CreateBody( scene );
			body.UseAnimGraph = false;
			body.Sequence.Name = "Jump_Standing";
			body.Sequence.Looping = true;

			var hairRenderer = Wear( body, hair, side == 1 );
			clothes[side] = [hairRenderer, Wear( body, jumper, side == 1 ), Wear( hairRenderer, jumper, side == 1 )];
		}

		for ( int frame = 0; frame < 8; frame++ )
		{
			scene.GameTick();

			for ( int i = 0; i < clothes[0].Count; i++ )
			{
				var skipping = clothes[0][i];
				var updating = clothes[1][i];
				Assert.AreEqual( i < 2, skipping.SkipsOwnAnimationUpdate, $"{skipping.Model.Name} on {skipping.BoneMergeTarget.Model.Name}" );
				Assert.IsFalse( updating.SkipsOwnAnimationUpdate );

				var a = skipping.GetBoneTransforms( true );
				var b = updating.GetBoneTransforms( true );
				Assert.AreEqual( b.Length, a.Length );
				for ( int bone = 0; bone < a.Length; bone++ )
				{
					Assert.IsTrue( a[bone].Position.Distance( b[bone].Position ) < 1e-3f, $"frame {frame} {skipping.Model.Name} bone {bone}: {a[bone].Position} vs {b[bone].Position}" );
					Assert.IsTrue( a[bone].Rotation.Distance( b[bone].Rotation ) < 0.01f, $"frame {frame} {skipping.Model.Name} bone {bone} rotation" );
				}

				Assert.IsTrue( skipping.SceneModel.Transform.Position.Distance( updating.SceneModel.Transform.Position ) < 1e-3f, "Scene model transform" );
				Assert.IsTrue( skipping.Bounds.Mins.Distance( updating.Bounds.Mins ) < 0.01f && skipping.Bounds.Maxs.Distance( updating.Bounds.Maxs ) < 0.01f, $"{skipping.Model.Name} bounds" );
			}
		}

		var jumping = clothes[0][1].GetBoneTransforms( true );
		Assert.IsTrue( jumping.Any( x => x.Position.z > 1 ), "The merged clothing follows the animated body" );
	}
}
