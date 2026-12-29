using FluentAssertions;
using InControl.Core.Models;
using InControl.Core.UX;
using InControl.ViewModels.ConversationView;
using Xunit;

namespace InControl.Core.Tests.ConversationView;

public class ConversationViewModelTests
{
    [Fact]
    public void Messages_InitiallyEmpty()
    {
        var vm = new ConversationViewModel();

        vm.Messages.Should().BeEmpty();
        vm.HasMessages.Should().BeFalse();
    }

    [Fact]
    public void ViewState_DefaultsToWelcome()
    {
        var vm = new ConversationViewModel();

        vm.ViewState.Should().Be(ConversationViewState.Welcome);
        vm.ShowWelcome.Should().BeTrue();
        vm.ShowEmptySession.Should().BeFalse();
        vm.ShowMessages.Should().BeFalse();
    }

    [Fact]
    public void LoadConversation_ShowsEmptySession_WhenNoMessages()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");

        vm.LoadConversation(conversation);

        vm.ViewState.Should().Be(ConversationViewState.EmptySession);
        vm.ShowEmptySession.Should().BeTrue();
    }

    [Fact]
    public void LoadConversation_ShowsMessages_WhenHasMessages()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test")
            .WithMessage(Message.User("Hello"));

        vm.LoadConversation(conversation);

        vm.ViewState.Should().Be(ConversationViewState.Messages);
        vm.ShowMessages.Should().BeTrue();
        vm.Messages.Should().HaveCount(1);
    }

    [Fact]
    public void LoadConversation_UpdatesSessionTitle()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("My Session");

        vm.LoadConversation(conversation);

        vm.SessionTitle.Should().Be("My Session");
    }

    [Fact]
    public void ClearConversation_ResetsToWelcome()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test")
            .WithMessage(Message.User("Hello"));
        vm.LoadConversation(conversation);

        vm.ClearConversation();

        vm.ViewState.Should().Be(ConversationViewState.Welcome);
        vm.Messages.Should().BeEmpty();
    }

    [Fact]
    public void AddUserIntent_AddsMessage()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);

        vm.AddUserIntent("Hello world");

        vm.Messages.Should().HaveCount(1);
        vm.Messages[0].Content.Should().Be("Hello world");
        vm.Messages[0].IsUser.Should().BeTrue();
    }

    [Fact]
    public void AddUserIntent_ChangesViewStateToMessages()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);

        vm.AddUserIntent("Test");

        vm.ViewState.Should().Be(ConversationViewState.Messages);
    }

    [Fact]
    public void BeginModelOutput_AddsStreamingPlaceholder()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);

        vm.BeginModelOutput("llama3.2");

        vm.Messages.Should().HaveCount(1);
        vm.Messages[0].IsStreaming.Should().BeTrue();
        vm.Messages[0].Model.Should().Be("llama3.2");
    }

    [Fact]
    public void AppendToModelOutput_UpdatesStreamingContent()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);
        vm.BeginModelOutput();

        vm.AppendToModelOutput("Hello ");
        vm.AppendToModelOutput("world");

        vm.Messages[0].Content.Should().Be("Hello world");
    }

    [Fact]
    public void CompleteModelOutput_ReplacesStreamingMessage()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);
        vm.BeginModelOutput();
        vm.AppendToModelOutput("Streaming...");

        var finalMessage = Message.Assistant("Final content", "llama3.2");
        vm.CompleteModelOutput(finalMessage);

        vm.Messages.Should().HaveCount(1);
        vm.Messages[0].Content.Should().Be("Final content");
        vm.Messages[0].IsStreaming.Should().BeFalse();
    }

    [Fact]
    public void CancelModelOutput_RemovesStreamingMessage()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);
        vm.BeginModelOutput();

        vm.CancelModelOutput();

        vm.Messages.Should().BeEmpty();
    }

    [Fact]
    public void ExecutionState_DefaultsToIdle()
    {
        var vm = new ConversationViewModel();

        vm.ExecutionState.Should().Be(ExecutionState.Idle);
        vm.IsExecuting.Should().BeFalse();
        vm.ShowExecutionIndicator.Should().BeFalse();
    }

    [Fact]
    public void ExecutionState_UpdatesIsExecuting()
    {
        var vm = new ConversationViewModel();

        vm.ExecutionState = ExecutionState.Running;

        vm.IsExecuting.Should().BeTrue();
        vm.ShowExecutionIndicator.Should().BeTrue();
    }

    [Fact]
    public void ExecutionStateText_ReflectsState()
    {
        var vm = new ConversationViewModel();

        vm.ExecutionState = ExecutionState.Streaming;

        vm.ExecutionStateText.Should().Be("Receiving output...");
    }

    [Fact]
    public void ElapsedTime_FormatsCorrectly()
    {
        var vm = new ConversationViewModel();

        vm.ElapsedTime = TimeSpan.FromSeconds(45);
        vm.ElapsedTimeText.Should().Be("45s");

        vm.ElapsedTime = TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(30));
        vm.ElapsedTimeText.Should().Be("2m 30s");
    }

    [Fact]
    public void CurrentModel_CanBeSet()
    {
        var vm = new ConversationViewModel();

        vm.CurrentModel = "llama3.2";

        vm.CurrentModel.Should().Be("llama3.2");
    }

    [Fact]
    public void GetConversation_ReturnsLoadedConversation()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);

        vm.GetConversation().Should().BeSameAs(conversation);
    }

    [Fact]
    public void GetConversation_ReturnsNull_WhenNotLoaded()
    {
        var vm = new ConversationViewModel();

        vm.GetConversation().Should().BeNull();
    }
}

public class ConversationViewStateTests
{
    [Fact]
    public void PropertyChanged_RaisedForViewState()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        var changed = new List<string>();
        vm.PropertyChanged += (s, e) => changed.Add(e.PropertyName!);

        vm.LoadConversation(conversation);

        changed.Should().Contain(nameof(vm.ViewState));
        changed.Should().Contain(nameof(vm.ShowWelcome));
        changed.Should().Contain(nameof(vm.ShowEmptySession));
        changed.Should().Contain(nameof(vm.ShowMessages));
    }

    [Fact]
    public void PropertyChanged_RaisedForExecutionState()
    {
        var vm = new ConversationViewModel();
        var changed = new List<string>();
        vm.PropertyChanged += (s, e) => changed.Add(e.PropertyName!);

        vm.ExecutionState = ExecutionState.Running;

        changed.Should().Contain(nameof(vm.ExecutionState));
        changed.Should().Contain(nameof(vm.IsExecuting));
        changed.Should().Contain(nameof(vm.ShowExecutionIndicator));
    }
    [Fact]
    public void LoadConversation_DropsTheStreamingMessage()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);
        vm.BeginModelOutput("m");

        vm.LoadConversation(conversation);

        vm.IsStreamingModelOutput.Should().BeFalse();
        vm.AppendToModelOutput("lost");
        vm.Messages.Should().BeEmpty();
    }

    [Fact]
    public void ReattachModelOutput_ShowsTextSoFar_AndKeepsPainting()
    {
        var vm = new ConversationViewModel();
        var conversation = Core.Models.Conversation.Create("Test");
        vm.LoadConversation(conversation);

        vm.ReattachModelOutput("m", "Hello");
        vm.AppendToModelOutput(" there");

        vm.IsStreamingModelOutput.Should().BeTrue();
        vm.Messages.Should().ContainSingle();
        vm.Messages[0].Content.Should().Be("Hello there");
        vm.Messages[0].IsStreaming.Should().BeTrue();
        vm.ShowMessages.Should().BeTrue();
    }

    [Fact]
    public void ReattachModelOutput_DoesNothing_WhenAlreadyStreaming()
    {
        var vm = new ConversationViewModel();
        vm.LoadConversation(Core.Models.Conversation.Create("Test"));
        vm.BeginModelOutput("m");
        vm.AppendToModelOutput("abc");

        vm.ReattachModelOutput("m", "abc");

        vm.Messages.Should().ContainSingle();
        vm.Messages[0].Content.Should().Be("abc");
    }

    [Fact]
    public void FinalizeModelOutput_EndsAReattachedReply()
    {
        var vm = new ConversationViewModel();
        vm.LoadConversation(Core.Models.Conversation.Create("Test"));
        vm.ReattachModelOutput("m", "partial");

        vm.FinalizeModelOutput();

        vm.IsStreamingModelOutput.Should().BeFalse();
        vm.Messages[0].IsStreaming.Should().BeFalse();
    }

    [Fact]
    public async Task MessageViewModel_BuffersStreamingContentAndThinking_AndFlushesInBatchesAndOnComplete()
    {
        var initialMessage = Message.Assistant(string.Empty, "llama3.2");
        var vm = new InControl.ViewModels.MessageViewModel(initialMessage, TimeSpan.FromMilliseconds(80))
        {
            IsStreaming = true
        };

        var contentNotifications = 0;
        var thinkingNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InControl.ViewModels.MessageViewModel.Content))
                Interlocked.Increment(ref contentNotifications);
            else if (e.PropertyName == nameof(InControl.ViewModels.MessageViewModel.Thinking))
                Interlocked.Increment(ref thinkingNotifications);
        };

        // Rapid burst of 100 tokens each should NOT fire 100 PropertyChanged events or clone Message per token.
        for (var i = 0; i < 100; i++)
        {
            vm.AppendThinking("t");
            vm.AppendContent("a");
        }

        ReferenceEquals(vm.Message, initialMessage).Should().BeTrue("streaming tokens must not clone Message per token");
        Volatile.Read(ref contentNotifications).Should().BeLessThan(5);
        Volatile.Read(ref thinkingNotifications).Should().BeLessThan(5);

        // After the batching interval, a batched snapshot notification fires.
        await Task.Delay(180);
        Volatile.Read(ref contentNotifications).Should().BeGreaterThanOrEqualTo(1);
        Volatile.Read(ref thinkingNotifications).Should().BeGreaterThanOrEqualTo(1);

        // Append trailing tokens and complete streaming -> flushes cleanly and updates Message once.
        vm.AppendThinking("-end");
        vm.AppendContent("-done");
        vm.CompleteStreaming();

        vm.IsStreaming.Should().BeFalse();
        vm.Thinking.Should().Be(new string('t', 100) + "-end");
        vm.Content.Should().Be(new string('a', 100) + "-done");
        vm.Message.Content.Should().Be(vm.Content);
        vm.CanSpeak.Should().BeTrue();
    }

    [Fact]
    public void LoadConversationKeepingReplyExtras_ReconcilesInPlaceWithoutClearingMessages()
    {
        var vm = new ConversationViewModel();
        var priorUser = Message.User("First question");
        var priorAssistant = Message.Assistant("First answer", "llama3.2");
        var initial = Core.Models.Conversation.Create("Session", "llama3.2")
            .WithMessage(priorUser)
            .WithMessage(priorAssistant);
        vm.LoadConversation(initial);

        var priorCard0 = vm.Messages[0];
        var priorCard1 = vm.Messages[1];

        // Simulate user prompt + streaming assistant output.
        vm.AddUserIntent("Second question");
        var userCard = vm.Messages[2];
        vm.BeginModelOutput("llama3.2");
        var streamingCard = vm.Messages[3];
        vm.AppendThinking("reasoning step 1");
        vm.AddActivity("Searched the web: test");
        vm.AppendToModelOutput("Second ");
        vm.AppendToModelOutput("answer");

        // Build the persisted conversation returned by ChatService (new Guids for the newly saved messages).
        var persistedUser = Message.User("Second question");
        var persistedAssistant = Message.Assistant("Second answer", "llama3.2");
        var updated = initial
            .WithMessage(persistedUser)
            .WithMessage(persistedAssistant);

        var collectionChanges = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        vm.Messages.CollectionChanged += (_, e) => collectionChanges.Add(e.Action);

        vm.LoadConversationKeepingReplyExtras(updated);

        collectionChanges.Should().BeEmpty("reconciling in place must not clear or replace items in Messages");
        vm.Messages.Should().HaveCount(4);
        vm.Messages[0].Should().BeSameAs(priorCard0);
        vm.Messages[1].Should().BeSameAs(priorCard1);
        vm.Messages[2].Should().BeSameAs(userCard);
        vm.Messages[3].Should().BeSameAs(streamingCard);

        vm.Messages[2].Id.Should().Be(persistedUser.Id);
        vm.Messages[3].Id.Should().Be(persistedAssistant.Id);
        vm.Messages[3].Content.Should().Be("Second answer");
        vm.Messages[3].Thinking.Should().Be("reasoning step 1");
        vm.Messages[3].Activity.Should().Be("Searched the web: test");
        vm.Messages[3].IsStreaming.Should().BeFalse();
        vm.Messages[3].CanSpeak.Should().BeTrue();
        vm.IsStreamingModelOutput.Should().BeFalse();
        vm.GetConversation().Should().BeSameAs(updated);
    }
}
