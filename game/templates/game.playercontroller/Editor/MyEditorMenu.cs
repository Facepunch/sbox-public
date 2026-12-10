public static class MyEditorMenu
{
	[Menu("Editor", "playercontrollertemplate/My Menu Option")]
	public static void OpenMyMenu()
	{
		EditorUtility.DisplayDialog("It worked!", "This is being called from your project's editor code!");
	}
}
