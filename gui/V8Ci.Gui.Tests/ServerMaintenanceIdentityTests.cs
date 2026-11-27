using System.Reflection;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerMaintenanceIdentityTests
{
    [Fact]
    public void MaintenanceLockHonorsConfiguredStateRoot()
    {
        var profile=new ServerProfile {StateRoot="/srv/custom-ci"};
        var method=typeof(ServersView).GetMethod("MaintenanceLock",BindingFlags.Static|BindingFlags.NonPublic)!;
        Assert.Equal("/srv/custom-ci/image-activation.lock",method.Invoke(null,[profile]));
    }
}
