public class Box3d : Module
{
	public Box3d()
	{
		Kind = Dll;
		ThirdParty = true;
		CompileAsC = true;

		CompileDefinitions = ["box3d_EXPORTS", "B3_ENABLE_ASSERT", "B3_MAX_WORLDS=16384"];
		IncludeDirectories = ["../engine/ThirdParty/box3d/include"];

		SourceFiles = ["src/**/*.c"];
		HeaderFiles = ["include/box3d/*.h", "src/*.h"];
		ExtraFiles = ["src/*.inl", "src/*.natvis"];
	}

	public override void Configure( Config config )
	{
		// Mesh BVH binning and partition compute the same bucket index twice and assert they agree, which
		// reassociation and reciprocals can break. Contraction is off for determinism.
		if ( Windows )
		{
			config.Cl["FloatingPointModel"] = "Precise";
			foreach ( var file in ResolvedFiles.Where( f => f.Path.EndsWith( "/wide8.c" ) && !f.Msvc.Contains( "/arch:AVX2" ) ) )
				file.Msvc.Add( "/arch:AVX2" );
		}
		else
		{
			config.Option( "-ffp-contract=off", "-fno-associative-math", "-fno-reciprocal-math" );
			foreach ( var file in ResolvedFiles.Where( f => f.Path.EndsWith( ".c" ) && !f.Clang.Contains( "-std=c17" ) ) )
				file.Clang.Add( "-std=c17" );
		}
	}
}
