namespace Sandbox;

public partial class SceneObject
{
	internal interface SceneObjectCallbacks : IValid
	{
		void OnBeforeObjectRender();
		void OnAfterObjectRender();
	}

	internal SceneObjectCallbacks CallbackTarget;

	/// <summary>
	/// Runs before its draw callbacks open their block, where a view it renders still draws custom objects (a view rendered
	/// inside the block skips them).
	/// </summary>
	internal Action BeforeCallbacks;

	internal void ExecuteBefore()
	{
		if ( !CallbackTarget.IsValid() ) return;
		CallbackTarget.OnBeforeObjectRender();
	}

	internal void ExecuteAfter()
	{
		if ( !CallbackTarget.IsValid() ) return;

		CallbackTarget.OnAfterObjectRender();
	}
}
