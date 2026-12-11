// Copyright (c) Heribert Gasparoli. SPDX-License-Identifier: AGPL-3.0-only

/// <summary>
/// A turn that read third-party text (LLMContext.ThirdPartyContentSeen) must write no automatic memory and no
/// failure lesson, because both would store text chosen by the outside author, ungated, into what later turns read as
/// knowledge. The other hooks keep running, and a clean turn still reaches the memory extraction and the reflection of a
/// failed skill call. The hooks run fire-and-forget, so each test waits for the hooks it expects and gives a skipped hook
/// a grace period to show up.
/// </summary>

using Klacks.Api.Domain.Constants;
using Klacks.Api.Domain.Services.Assistant.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Klacks.UnitTest.Domain.Services.Assistant;

[TestFixture]
public class LLMBackgroundTaskServiceThirdPartyTurnTests
{
    private const string UserMessage = "Handle my inbox.";
    private const string Answer = "I read the mail.";
    private const string SkillName = "move_email_to_folder";
    private static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SkippedHookGrace = TimeSpan.FromMilliseconds(300);

    private IAutoMemoryExtractionService _memory = null!;
    private ITurnReflectionService _reflection = null!;
    private ISkillLearningCaseCollector _learning = null!;
    private IAgentSkillRepository _skills = null!;
    private TaskCompletionSource _memoryRan = null!;
    private TaskCompletionSource _reflectionRan = null!;
    private TaskCompletionSource _learningRan = null!;
    private TaskCompletionSource _auditRan = null!;
    private LLMBackgroundTaskService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _memoryRan = NewSignal();
        _reflectionRan = NewSignal();
        _learningRan = NewSignal();
        _auditRan = NewSignal();

        _memory = Substitute.For<IAutoMemoryExtractionService>();
        _memory.ExtractAndStoreMemoriesAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(_ => Signal(_memoryRan));
        _reflection = Substitute.For<ITurnReflectionService>();
        _reflection.ReflectAsync(Arg.Any<TurnReflectionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Signal(_reflectionRan));
        _learning = Substitute.For<ISkillLearningCaseCollector>();
        _learning.CollectFromTurnAsync(Arg.Any<SkillLearningTurn>(), Arg.Any<CancellationToken>())
            .Returns(_ => Signal(_learningRan));
        _skills = Substitute.For<IAgentSkillRepository>();
        _skills.GetByNameAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _auditRan.TrySetResult();
                return Task.FromResult<AgentSkill?>(null);
            });

        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IConversationCompactionService>());
        services.AddSingleton(_memory);
        services.AddSingleton(_reflection);
        services.AddSingleton(_learning);
        services.AddSingleton(_skills);
        services.AddSingleton(Substitute.For<ITrajectoryCaptureService>());
        services.AddSingleton(Substitute.For<IAnswerGroundingEvaluator>());
        var provider = services.BuildServiceProvider();

        _service = new LLMBackgroundTaskService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<ILogger<LLMBackgroundTaskService>>());
    }

    [Test]
    public async Task ATurnThatReadThirdPartyText_WritesNoAutoMemory()
    {
        _service.RunBackgroundTasks(
            new Agent { Id = Guid.NewGuid() }, Conversation(), Context(thirdPartyContentSeen: true), Answer, SuccessfulCall());

        await WaitFor(_learningRan, _auditRan);
        await Task.Delay(SkippedHookGrace);

        await _memory.DidNotReceiveWithAnyArgs().ExtractAndStoreMemoriesAsync(default, default!, default!, default!);
    }

    [Test]
    public async Task ATurnThatReadThirdPartyText_WritesNoFailureLesson()
    {
        _service.RunBackgroundTasks(
            new Agent { Id = Guid.NewGuid() }, Conversation(), Context(thirdPartyContentSeen: true), Answer, FailedCall());

        await WaitFor(_learningRan, _auditRan);
        await Task.Delay(SkippedHookGrace);

        await _reflection.DidNotReceiveWithAnyArgs().ReflectAsync(default!, default);
    }

    [Test]
    public async Task ACleanTurn_StillExtractsMemories()
    {
        _service.RunBackgroundTasks(
            new Agent { Id = Guid.NewGuid() }, Conversation(), Context(thirdPartyContentSeen: false), Answer, SuccessfulCall());

        await WaitFor(_memoryRan);

        await _memory.Received(1).ExtractAndStoreMemoriesAsync(Arg.Any<Guid>(), UserMessage, Answer, Arg.Any<string>());
    }

    [Test]
    public async Task ACleanTurn_StillReflectsOnAFailedSkillCall()
    {
        _service.RunBackgroundTasks(
            new Agent { Id = Guid.NewGuid() }, Conversation(), Context(thirdPartyContentSeen: false), Answer, FailedCall());

        await WaitFor(_reflectionRan);

        await _reflection.Received(1).ReflectAsync(
            Arg.Is<TurnReflectionRequest>(request => request.Trigger == ReflectionTriggers.SkillFailure),
            Arg.Any<CancellationToken>());
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task Signal(TaskCompletionSource signal)
    {
        signal.TrySetResult();
        return Task.CompletedTask;
    }

    private static async Task WaitFor(params TaskCompletionSource[] signals) =>
        await Task.WhenAll(signals.Select(signal => signal.Task)).WaitAsync(HookTimeout);

    private static List<LLMFunctionCall> SuccessfulCall() =>
        new() { new() { FunctionName = SkillName, Success = true } };

    private static List<LLMFunctionCall> FailedCall() =>
        new() { new() { FunctionName = SkillName, Success = false, Result = "Error: the folder does not exist" } };

    private static LLMConversation Conversation() => new()
    {
        ConversationId = Guid.NewGuid().ToString(),
        UserId = Guid.NewGuid().ToString()
    };

    private static LLMContext Context(bool thirdPartyContentSeen) => new()
    {
        Message = UserMessage,
        UserId = Guid.NewGuid().ToString(),
        Language = "en",
        ThirdPartyContentSeen = thirdPartyContentSeen,
        AvailableFunctions = new List<LLMFunction> { new() { Name = SkillName } }
    };
}
