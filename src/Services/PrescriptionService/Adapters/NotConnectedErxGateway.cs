// Copyright (c) Aurelianware, Inc. All rights reserved.
// Licensed under the Business Source License 1.1. See LICENSE in the repository root.

using CloudDentalOffice.Contracts.Prescriptions;

namespace PrescriptionService.Adapters;

/// <summary>
/// Stands in when no real eRx provider is configured outside development. Every call fails, so no
/// prescription can be marked sent and no made-up history, pharmacy or interaction check is returned.
/// </summary>
public sealed class NotConnectedErxGateway : IErxGateway
{
    public Task<ErxSendResult> SendPrescriptionAsync(ErxPrescriptionPayload payload, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<ErxCancelResult> CancelPrescriptionAsync(string erxPrescriptionId, string reason, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<List<DrugInteractionAlertDto>> CheckInteractionsAsync(ErxInteractionCheckPayload payload, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<List<MedicationHistoryDto>> GetMedicationHistoryAsync(string erxPatientId, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<List<PharmacyDto>> SearchPharmaciesAsync(PharmacySearchRequest request, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<PrescriptionBenefitDto> CheckBenefitsAsync(string erxPatientId, string rxNormCode, string? pharmacyNcpdpId, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<ErxPrescriberRegistrationResult> RegisterPrescriberAsync(ErxPrescriberPayload payload, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<string> GetSsoUrlAsync(string clinicianId, string? patientId, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<ErxRefillResult> RespondToRefillAsync(string erxPrescriptionId, bool approved, string? denialReason, int? newRefillCount, CancellationToken ct = default) => throw new ErxNotConnectedException();
    public Task<List<ErxNotification>> GetNotificationsAsync(string clinicianId, CancellationToken ct = default) => throw new ErxNotConnectedException();
}

public sealed class ErxNotConnectedException()
    : Exception("Electronic prescribing is not connected. Nothing was sent to a pharmacy.");

public static class ErxNotConnectedResponses
{
    /// <summary>Answers 503 with a plain message when a request needs the missing eRx provider.</summary>
    public static IApplicationBuilder UseErxNotConnectedResponses(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            catch (ErxNotConnectedException ex) when (!context.Response.HasStarted)
            {
                context.Response.Clear();
                await Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
            }
        });
}
