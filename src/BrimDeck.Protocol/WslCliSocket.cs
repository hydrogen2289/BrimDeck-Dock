namespace BrimDeck.Protocol;

// One connection to a distribution's agent on its CLI socket (brim and brim-notify inside the distribution). Each frame is
// answered in turn: a status by the agent itself, a message the agent hands on to BrimDeck by BrimDeck's reply (relay), and
// anything else is refused. Kept apart from the agent so that it can be tested over a real socket on Windows too.
public static class WslCliSocket
{
    // The messages the agent hands on to BrimDeck: notices, brim notify list and remove, and a coding agent's report of its
    // session (brim hook, brim agent report), which BrimDeck takes as it takes one from the pipe.
    public static bool Relays(string? type) => type is NoticeTypes.Notify or NoticeTypes.List or NoticeTypes.Remove or NoticeTypes.Agent;

    // Serves the connection until the sender closes it, sends nothing for a while, or waits for how its notice ends: then
    // waitResult(id, timeoutMs) keeps the connection for that result, and nothing more is read.
    public static async Task ServeAsync(Stream stream, Func<NoticeMessage, Task<NoticeMessage>> relay, Func<string> status,
        Func<string, long?, Task> waitResult, CancellationToken token)
    {
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            while (await NoticeFrames.ReadMessageAsync(stream, idle.Token) is { } message)
            {
                NoticeMessage reply;
                if (message.Type == NoticeTypes.Status) reply = NoticeProtocol.Reply(NoticeResults.Accepted, status());
                else if (!Relays(message.Type)) reply = NoticeProtocol.Reply(NoticeResults.Rejected, "unknown-type");
                else reply = await relay(message);
                await NoticeFrames.WriteAsync(stream, reply, idle.Token);
                if (reply.Waiting == true && message.EventId is { } id) { await waitResult(id, message.TimeoutMs); return; }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or System.Net.Sockets.SocketException) { }
    }
}
