using System;
using System.IO;
using WixToolset.Dtf.WindowsInstaller;

public static class JavaDetection
{
    [CustomAction]
    public static ActionResult RepairPrivateJava(Session session)
    {
        var feature = session.Features["PrivateJava"];
        if (feature.CurrentState != InstallState.Local)
        {
            feature.RequestState = InstallState.Local;
            session.Log("Repair will install the missing private Java 25 runtime.");
        }
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult FindJava25(Session session)
    {
        const string property = "BSL_EXTERNAL_JAVA";
        session[property] = "";
        try
        {
            string installation = session["INSTALLFOLDER"];
            if (string.IsNullOrEmpty(installation))
                installation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review");
            string external = JavaRuntime.FindCompatible(JavaRuntime.SystemCandidates(), installation);
            if (external != null) session[property] = external;
            session.Log(external == null ? "No compatible installed Java 25 x64." : "Reusing installed Java 25 x64.");
            return ActionResult.Success;
        }
        catch (Exception error)
        {
            session.Log("Java discovery failed: " + error);
            return ActionResult.Failure;
        }
    }
}
