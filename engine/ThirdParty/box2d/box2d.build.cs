public class Box2d : Module
{
	public Box2d()
	{
		Kind = Dll;
		ThirdParty = true;
		CompileAsC = true;

		CompileDefinitions = ["box2d_EXPORTS"];
		IncludeDirectories = ["../engine/ThirdParty/box2d/include"];

		SourceFiles = ["src/**/*.c"];
		HeaderFiles = ["include/box2d/*.h", "src/*.h"];
	}
}
