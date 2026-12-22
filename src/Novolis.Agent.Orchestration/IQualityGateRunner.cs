namespace Novolis.Agent.Orchestration;

public interface IQualityGateRunner
{
    Task<QualityGateResult> RunAsync(
        QualityGate gate,
        string workingDirectory,
        CancellationToken cancellationToken = default);
}
