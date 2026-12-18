// Namespaces every internal file can see without its own using directive.
//
// This is what keeps the internal namespace topology cheap to change: renaming or
// splitting one of these namespaces edits this file instead of the hundreds of files
// that used to import it themselves. Folders are a navigation tool here, not a
// namespace mirror, so moving a file between folders costs no code change at all.
global using YaOpt.Defines;
global using YaOpt.Helpers;
global using YaOpt.Helpers.Pathfinding;
global using YaOpt.Helpers.ThreadLocal;
global using YaOpt.Helpers.ThreadSafe;
global using YaOpt.Patches;
global using YaOpt.Patches.Early;
global using YaOpt.Prepatch;
global using YaOpt.Settings;
