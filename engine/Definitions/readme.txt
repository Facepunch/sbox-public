

Class Attributes:

	
	[Handles:Sandbox.ManagedTypeName] 
	
	Set a class to use a handle system. On creation we
	call a managed function to get a handle (an int) and we store that in the native object.
	Any time we pass the native object to managed, we pass the int and look up the real object.
	In the destructor of the native object we call into native to destroy the handle. Which
	ensures that the pointer is cleared and can't try to be used.