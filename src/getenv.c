// Replaces the .NET runtime's identical function. Theirs shares an object file with code that needs Foundation, and
// loading Foundation took about a third of the time dg needs to start. See StartupShim in dotgrep.csproj.
#include <stdlib.h>
char *SystemNative_GetEnv(const char *name) { return getenv(name); }
