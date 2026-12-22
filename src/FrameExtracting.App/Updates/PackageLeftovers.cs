using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace FrameExtracting.App.Updates;

// An update removes the old version's files itself. This removes what can stay behind anyway: files of a version that a
// newer one was extracted over, and the work folder of an update that was interrupted or could not be deleted.
internal static class PackageLeftovers
{
    // Everything releases have shipped under names that later ones dropped. Nothing else is touched, because people
    // can keep their own files in the folder.
    private static readonly string[] Dropped =
    [
        "FrameExtracting.App.deps.json", "FrameExtracting.App.dll", "FrameExtracting.App.exe", "FrameExtracting.App",
        "FrameExtracting.App.pdb", "FrameExtracting.App.runtimeconfig.json", "Microsoft.Toolkit.Uwp.Notifications.dll",
        // Its name contains the .NET version.
        "mscordaccore_amd64_amd64_*.dll"
    ];

    // Call it only while no other copy runs from `root`.
    internal static void Remove(string root)
    {
        try
        {
            PortablePackage.RejectLink(root);
            var package = PortablePackage.Read(root);
            foreach (var file in Dropped.SelectMany(name => Directory.GetFiles(root, name)))
            {
                if (!package.Files.Contains(Path.GetFileName(file)))
                {
                    Delete(file);
                }
            }

            foreach (var work in Directory.GetDirectories(root, PortablePackage.WorkPrefix + "*"))
            {
                if (!PortableUpdater.HoldsOnlyCopy(work))
                {
                    PortableUpdater.RemoveWork(work);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Trace.WriteLine(error);
        }
    }

    private static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
    }
}
