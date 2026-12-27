using System.Collections;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace UnityMcp.Tests.Playmode.Shared
{
    public class PlaymodeSmokeTests
    {
        [UnityTest]
        public IEnumerator Playmode_ReportsPlayingAndTogglesPauseViaRpc()
        {
            // Unity PlayMode tests run inside PlayMode; exiting PlayMode inside a PlayMode test
            // aborts the Unity Test Runner itself. Verify PlayMode state and pause toggling instead.
            Assert.IsTrue(EditorApplication.isPlaying, "Expected Unity to be in PlayMode");

            var info = PlaymodeRpcTestHarness.Invoke("unity.get_project_info");
            Assert.IsTrue(info.Value<bool>("isPlaying"), "unity.get_project_info should report isPlaying=true");

            // In -batchmode -nographics runs, toggling pause triggers EditorApplicationLayout.SetPlaymodeLayout(),
            // which logs "[Error] No graphic device is available to initialize the view."
            bool headless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null;
            bool prevIgnore = LogAssert.ignoreFailingMessages;
            bool originallyPaused = EditorApplication.isPaused;
            if (headless) LogAssert.ignoreFailingMessages = true;

            try
            {
                var pauseResult = PlaymodeRpcTestHarness.Invoke("unity.pause");
                Assert.AreEqual(!originallyPaused, pauseResult.Value<bool>("paused"));
                Assert.AreEqual(!originallyPaused, EditorApplication.isPaused);

                var unpauseResult = PlaymodeRpcTestHarness.Invoke("unity.pause");
                Assert.AreEqual(originallyPaused, unpauseResult.Value<bool>("paused"));
                Assert.AreEqual(originallyPaused, EditorApplication.isPaused);

                yield return null;
                Assert.IsTrue(EditorApplication.isPlaying);
            }
            finally
            {
                EditorApplication.isPaused = originallyPaused;
                LogAssert.ignoreFailingMessages = prevIgnore;
            }
        }

        [UnityTest]
        public IEnumerator Playmode_CreateResolveAndDeleteObjectViaRpc()
        {
            var created = PlaymodeRpcTestHarness.Invoke("unity.create_object", new JObject
            {
                ["name"] = "__mcp_playmode_smoke_obj"
            });

            var idToken = created["id"];
            Assert.IsNotNull(idToken, "unity.create_object must return an object id");

            try
            {
                yield return null;

                var details = PlaymodeRpcTestHarness.Invoke("unity.get_object_details", new JObject
                {
                    ["id"] = idToken
                });
                Assert.AreEqual("__mcp_playmode_smoke_obj", details["name"]?.ToString());
            }
            finally
            {
                PlaymodeRpcTestHarness.Invoke("unity.delete_object", new JObject
                {
                    ["id"] = idToken
                });
            }

            yield return null;
        }
    }
}
