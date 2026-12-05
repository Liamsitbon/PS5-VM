using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Ps5Vm.Editor
{
    public static class ConsoleBuild
    {
        private const string ScenePath = "Assets/PS5VM/Console.unity";

        [MenuItem("PS5 VM/Open Console Scene")]
        public static void OpenConsole()
        {
            PrepareScene();
            EditorSceneManager.OpenScene(ScenePath);
        }

        public static void PrepareScene()
        {
            if (!File.Exists(ScenePath))
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                if (!EditorSceneManager.SaveScene(scene, ScenePath))
                    throw new BuildFailedException("Unable to save the console scene.");
            }
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        }

        public static void BuildPlayStation5()
        {
            if (!Enum.TryParse("PS5", out BuildTarget target) ||
                !Enum.TryParse("PS5", out BuildTargetGroup group) ||
                !BuildPipeline.IsBuildTargetSupported(group, target))
                throw new BuildFailedException("PlayStation 5 Build Support is unavailable in this Unity Editor.");

            PrepareScene();
            if (EditorUserBuildSettings.activeBuildTarget != target)
                throw new BuildFailedException("Start Unity with -buildTarget PS5 before invoking this build.");
            string[] args = Environment.GetCommandLineArgs();
            int outputArg = Array.IndexOf(args, "-ps5vmOutput");
            if (outputArg < 0 || outputArg == args.Length - 1)
                throw new BuildFailedException("Specify -ps5vmOutput followed by the output folder.");

            var options = new BuildPlayerOptions {
                scenes = new[] { ScenePath },
                targetGroup = group,
                target = target,
                locationPathName = Path.GetFullPath(args[outputArg + 1])
            };
            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException($"PlayStation 5 build ended with {report.summary.result}.");
            Debug.Log($"PS5 VM package written to {report.summary.outputPath}");
        }
    }
}
