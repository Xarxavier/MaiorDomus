using Maiordomus.Application.Features.Conversations;

namespace Maiordomus.Application.Tests.Features.Conversations;

/// <summary>The chat shows a fixed label per kind of tool, never the tool's raw name.</summary>
public class AgentProgressLabelsTests
{
    [Theory]
    [InlineData("finance_list_accounts", AgentProgressLabels.Finance)]
    [InlineData("mcp__maiordomus__finance_add_transaction", AgentProgressLabels.Finance)]
    [InlineData("mem_search", AgentProgressLabels.Memory)]
    [InlineData("mcp__maiordomus__mem_save", AgentProgressLabels.Memory)]
    [InlineData("note_create", AgentProgressLabels.Notes)]
    [InlineData("mcp__maiordomus__note_list", AgentProgressLabels.Notes)]
    [InlineData("reminder_create", AgentProgressLabels.Reminders)]
    [InlineData("mcp__maiordomus__reminder_list", AgentProgressLabels.Reminders)]
    [InlineData("mcp__mail__search_mail", AgentProgressLabels.Mail)]
    [InlineData("read_mailbox", AgentProgressLabels.Mail)]
    [InlineData("terminal_tabs", AgentProgressLabels.Terminal)]
    [InlineData("mcp__maiordomus__terminal_send", AgentProgressLabels.Terminal)]
    [InlineData("repo_clone", AgentProgressLabels.Terminal)]
    [InlineData("mcp__maiordomus__repo_clone", AgentProgressLabels.Terminal)]
    [InlineData("WebSearch", AgentProgressLabels.Other)]
    [InlineData("mcp__maiordomus__message_react", AgentProgressLabels.Other)]
    [InlineData("repo_clone_extra", AgentProgressLabels.Other)]
    [InlineData("mcp__mail__", AgentProgressLabels.Mail)]
    [InlineData("mcp__claude_ai_Gmail__search_threads", AgentProgressLabels.Mail)]
    [InlineData("", AgentProgressLabels.Other)]
    public void Each_tool_name_maps_to_its_fixed_label(string tool, string expected)
    {
        Assert.Equal(expected, AgentProgressLabels.For(tool));
    }

    [Fact]
    public void The_last_mcp_segment_decides_except_that_any_mail_server_is_mail()
    {
        // A mail server's tools are mail work whatever their own name; for the other rows the server part never decides.
        Assert.Equal(AgentProgressLabels.Mail, AgentProgressLabels.For("mcp__gmail__list_labels"));
        Assert.Equal(AgentProgressLabels.Finance, AgentProgressLabels.For("mcp__note_server__finance_report"));
    }

    [Fact]
    public void The_labels_are_the_ones_the_chat_shows()
    {
        Assert.Equal("💰 Checking your finances…", AgentProgressLabels.Finance);
        Assert.Equal("🧠 Looking through memory…", AgentProgressLabels.Memory);
        Assert.Equal("📝 Working on your notes…", AgentProgressLabels.Notes);
        Assert.Equal("⏰ Working on your reminders…", AgentProgressLabels.Reminders);
        Assert.Equal("✉️ Reading your mail…", AgentProgressLabels.Mail);
        Assert.Equal("💻 Working in the terminal…", AgentProgressLabels.Terminal);
        Assert.Equal("🔧 Working…", AgentProgressLabels.Other);
    }
}
