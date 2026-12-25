namespace AntigravityGateway.Services;

/// <summary>
/// Implements <c>store: false</c>: when disposed, deletes the conversation created by the current request.
/// Only assign <see cref="CreatedConversationId"/> for a conversation this very request started.
/// </summary>
internal sealed class SingleUseConversationCleanup(IAgyCliRunner runner, ILogger logger, bool enabled) : IDisposable
{
    public string? CreatedConversationId { get; set; }

    public void Dispose()
    {
        if (enabled && !string.IsNullOrWhiteSpace(CreatedConversationId))
        {
            // Runs in the background so the client neither waits for the CLI nor cancels the cleanup by disconnecting.
            _ = DeleteAsync(CreatedConversationId);
        }
    }

    private async Task DeleteAsync(string conversationId)
    {
        try
        {
            if (!await runner.DeleteConversationAsync(conversationId, CancellationToken.None))
            {
                logger.LogWarning("Could not delete single-use conversation '{ConversationId}'.", conversationId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete single-use conversation '{ConversationId}'.", conversationId);
        }
    }
}
