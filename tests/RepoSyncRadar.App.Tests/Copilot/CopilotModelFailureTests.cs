using Microsoft.Copilot;
using RepoSyncRadar.App.Copilot;
using Xunit;

namespace RepoSyncRadar.App.Tests.Copilot;

public sealed class CopilotModelFailureTests
{
    [Fact]
    public void Retry_And_Transport_Metadata_Are_Not_A_Final_Model_Result()
    {
        var collector = new CopilotModelFailureCollector();
        var failure = Assert.IsType<ModelCallFailureEvent>(SessionEvent.FromJson("""
            {
                "type":"model.call_failure",
                "data":{"model":"offline-test","source":"top_level","statusCode":400,"retryAttempt":2,
                        "requestBodyBytes":8192,"websocketFallbackReason":"connect_failed",
                        "websocketFallbackAfterMs":125}
            }
            """));
        collector.Observe(failure);
        collector.Observe(Error());

        Assert.Equal(2, failure.Data.RetryAttempt);
        Assert.Equal(ModelCallFailureSource.TopLevel, failure.Data.Source);
        Assert.Equal(8192, failure.Data.RequestBodyBytes);
        Assert.Equal(ModelCallWebSocketFallbackReason.ConnectFailed, failure.Data.WebsocketFallbackReason);
        Assert.Equal(TimeSpan.FromMilliseconds(125), failure.Data.WebsocketFallbackAfter);
        Assert.Null(collector.Classify(new InvalidOperationException("A retry is not a final result.")));
    }

    [Theory]
    [InlineData("http_400", CopilotModelFailureKind.InvalidRequest)]
    [InlineData("http_413", CopilotModelFailureKind.InputTooLarge)]
    [InlineData("http_429", CopilotModelFailureKind.RateLimited)]
    [InlineData("http_4xx", CopilotModelFailureKind.RequestRejected)]
    [InlineData("http_5xx", CopilotModelFailureKind.ServerError)]
    [InlineData("transport_error", CopilotModelFailureKind.TransportError)]
    public void Final_Result_Classifies_Actual_Session_Error_And_Preserves_Cause(string result, CopilotModelFailureKind kind)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final(result));
        Assert.Null(collector.Classify(new InvalidOperationException("JSON parsing failed")));
        collector.Observe(Error());
        var original = new InvalidOperationException("runtime error");

        var classified = Assert.IsType<CopilotModelFailureException>(collector.Classify(original));

        Assert.Equal(kind, classified.Kind);
        Assert.Same(original, classified.InnerException);
    }

    [Theory]
    [InlineData("empty_turn", CopilotModelFailureKind.EmptyTurn)]
    [InlineData("static_context_blocked", CopilotModelFailureKind.StaticContextBlocked)]
    [InlineData("request_too_large", CopilotModelFailureKind.InputTooLarge)]
    public void Query_Error_Code_Classifies_Without_A_Model_Result(string code, CopilotModelFailureKind kind)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(CodedError(code));
        var original = new InvalidOperationException("runtime error");

        var classified = Assert.IsType<CopilotModelFailureException>(collector.Classify(original));

        Assert.Equal(kind, classified.Kind);
        Assert.Same(original, classified.InnerException);
        Assert.Null(collector.Classify(new OperationCanceledException(TestContext.Current.CancellationToken)));
        Assert.Null(collector.Classify(new TimeoutException()));
    }

    [Theory]
    [InlineData("empty_turn")]
    [InlineData("static_context_blocked")]
    [InlineData("request_too_large")]
    public void Coded_NonQuery_And_Subagent_Errors_Do_Not_Classify_Root_Send(string code)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(CodedError(code, "notification"));
        Assert.Null(collector.Classify(new InvalidOperationException()));

        var subagentError = CodedError(code);
        subagentError.AgentId = "subagent";
        collector.Observe(subagentError);
        Assert.Null(collector.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void Unknown_Query_Error_Code_Preserves_Final_Model_Result()
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(CodedError("future_unknown"));

        var classified = Assert.IsType<CopilotModelFailureException>(collector.Classify(new InvalidOperationException()));
        Assert.Equal(CopilotModelFailureKind.RateLimited, classified.Kind);
    }

    [Fact]
    public void Known_Query_Error_Code_Takes_Precedence_Over_Model_Result()
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(CodedError("static_context_blocked"));

        var classified = Assert.IsType<CopilotModelFailureException>(collector.Classify(new InvalidOperationException()));
        Assert.Equal(CopilotModelFailureKind.StaticContextBlocked, classified.Kind);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("other_error")]
    [InlineData("future_unknown")]
    public void Later_Success_Or_Unknown_Result_Does_Not_Recycle_Earlier_Failure(string result)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(Final(result));
        collector.Observe(Error());

        Assert.Null(collector.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void Subagent_Results_And_Errors_Do_Not_Classify_Root_Send()
    {
        var collector = new CopilotModelFailureCollector();
        var result = Final("http_429");
        result.AgentId = "subagent";
        collector.Observe(result);
        collector.Observe(Error());
        Assert.Null(collector.Classify(new InvalidOperationException()));

        collector.Observe(Final("http_413"));
        var error = Error();
        error.AgentId = "subagent";
        var fresh = new CopilotModelFailureCollector();
        fresh.Observe(Final("http_413"));
        fresh.Observe(error);
        Assert.Null(fresh.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void Cancellation_Timeout_And_New_Send_Are_Not_Reclassified()
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_5xx"));
        collector.Observe(Error());

        Assert.Null(collector.Classify(new OperationCanceledException(TestContext.Current.CancellationToken)));
        Assert.Null(collector.Classify(new TimeoutException()));
        Assert.Null(new CopilotModelFailureCollector().Classify(new InvalidOperationException()));
    }

    [Theory]
    [InlineData("""{"type":"model.call_start","data":{"turnId":"next"}}""")]
    [InlineData("""{"type":"assistant.turn_start","data":{"turnId":"next"}}""")]
    [InlineData("""{"type":"tool.execution_start","data":{"toolName":"radar_read","toolCallId":"next"}}""")]
    public void New_Operation_Does_Not_Mislabel_NonModel_Failure(string json)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(SessionEvent.FromJson(json));
        collector.Observe(Error());

        Assert.Null(collector.Classify(new InvalidOperationException("tool failed")));
    }

    [Theory]
    [InlineData("notification")]
    [InlineData("authentication")]
    [InlineData("authorization")]
    [InlineData("quota")]
    [InlineData("rate_limit")]
    [InlineData("context_limit")]
    [InlineData("model")]
    [InlineData("future_unknown")]
    public void NonQuery_Root_Error_Does_Not_Promote_Preceding_Model_Result(string errorType)
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(Error(errorType));

        Assert.Null(collector.Classify(new InvalidOperationException("unrelated root error")));
    }

    [Fact]
    public void NonQuery_Root_Error_Clears_Previously_Classified_Failure()
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(Error());
        collector.Observe(Error("notification"));

        Assert.Null(collector.Classify(new InvalidOperationException("notification failed")));
    }

    [Fact]
    public void Root_Error_Consumes_Preceding_Model_Result()
    {
        var collector = new CopilotModelFailureCollector();
        collector.Observe(Final("http_429"));
        collector.Observe(Error("notification"));
        collector.Observe(Error());

        Assert.Null(collector.Classify(new InvalidOperationException("later query failed")));
    }

    private static SessionEvent Final(string result)
        => SessionEvent.FromJson($$$"""{"type":"model.call_final_result","data":{"model":"offline-test","result":"{{{result}}}"}}""");

    private static SessionEvent Error(string errorType = "query")
        => SessionEvent.FromJson($$$"""{"type":"session.error","data":{"errorType":"{{{errorType}}}","message":"synthetic"}}""");

    private static SessionEvent CodedError(string code, string errorType = "query")
        => SessionEvent.FromJson($$$"""{"type":"session.error","data":{"errorType":"{{{errorType}}}","errorCode":"{{{code}}}","message":"synthetic"}}""");
}
