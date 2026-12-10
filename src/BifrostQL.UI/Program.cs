using BifrostQL.UI;
using Velopack;

// Velopack installer/updater lifecycle hooks. Must run before anything else:
// during install/update the installer relaunches the exe with --veloapp-* args
// and this call handles them and exits.
VelopackApp.Build().Run();

return await BifrostUiApp.RunAsync(args);
