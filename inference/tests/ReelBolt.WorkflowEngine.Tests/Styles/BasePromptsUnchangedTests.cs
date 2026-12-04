using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Agents.Production;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Styles;

/// <summary>
/// The base story editor and edit director system prompts, and the edit room charter, are byte-identical to master (dc66550b7): the dynamic edit's
/// wording lives in the style nudge, added only to a run that has dynamics, so a run without it prompts as before.
/// The hashes were computed from the master text of both copies (the agent's in-process fallback and the seeded row).
/// A change to a base prompt must be deliberate: update the hash with it.
/// </summary>
public class BasePromptsUnchangedTests
{
    // S46 (second commit) adds the "order" field to both prompts (story editor and edit director, both copies each); the two hashes below are the new baseline.
    // S46 fourth commit: the edit director's "keep view order" rule now yields to the editor's "order" word; new director hash.
    private const string StoryEditorMasterSha256 = "2409017a83fa59c22da603491f85615a512620feadd5c4bb0a4af649bfe83ef9";
    private const string EditDirectorMasterSha256 = "c1ea5beb6fd2bf508b940f67a2cd3891efe63e2e90adb78b94074a2d12b9dc0c";

    private const string EditRoomCharterMasterSha256 = "4387290092425645dad41dca0cd12d5586ee240518d201c936fefa13563912cf";

    [Fact]
    public void The_edit_room_charter_is_master_s() =>
        Sha(ReelBolt.WorkflowEngine.Execution.StepExecutors.EditRoomStepExecutor.EditRoomCharterPrompt).Should().Be(EditRoomCharterMasterSha256);

    [Fact]
    public void The_story_editor_prompt_is_master_s_in_both_copies() =>
        Both(typeof(VideoStoryEditorAgent), AgentType.VideoStoryEditor).Should().AllBe(StoryEditorMasterSha256);

    [Fact]
    public void The_edit_director_prompt_is_master_s_in_both_copies() =>
        Both(typeof(VideoEditDirectorAgent), AgentType.VideoEditDirector).Should().AllBe(EditDirectorMasterSha256);

    private static string[] Both(System.Type agentType, AgentType builtIn)
    {
        string fallback = (string)agentType.GetField("DefaultPrompt", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var seeded = (Dictionary<AgentType, (string Name, string Description, string SystemPrompt, string Color)>)
            typeof(DatabaseSeeder).GetField("BuiltInAgents", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        return [Sha(fallback), Sha(seeded[builtIn].SystemPrompt)];
    }

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
