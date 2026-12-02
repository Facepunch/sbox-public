// Surface contract level 1: what a surface written against it may rely on (docs/reference/borealis-slang-materials.md,
// docs/reference/shader-api.md). A surface states its level by importing this module; a later level is a module beside it,
// and this one keeps its meaning.
module v1;

__exported import sbox.surface;
