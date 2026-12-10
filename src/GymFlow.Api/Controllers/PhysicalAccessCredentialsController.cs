using GymFlow.Application.DTOs.PhysicalAccess;
using GymFlow.Application.Exceptions;
using GymFlow.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Security.Claims;

namespace GymFlow.Api.Controllers;

[ApiController]
[Route("api/physical-access/credentials")]
[Authorize(Roles = "Admin")]
public class PhysicalAccessCredentialsController : ControllerBase
{
    private readonly PhysicalAccessCredentialService
        _credentialService;

    public PhysicalAccessCredentialsController(
        PhysicalAccessCredentialService credentialService)
    {
        _credentialService = credentialService;
    }

    [HttpPost]
    public async Task<IActionResult> Create(
        CreatePhysicalAccessCredentialRequest request,
        [FromHeader(Name = "X-Avelri-Audit-Reason")] string? reason = null)
    {
        if (!TryGetIdentity(out var gymId, out var actorUserId))
            return Unauthorized();

        try
        {
            var credential =
                await _credentialService.CreateAsync(
                    gymId,
                    request,
                    actorUserId,
                    reason);

            if (credential is null)
            {
                return Conflict(new
                {
                    message =
                        "Não foi possível cadastrar a credencial de acesso."
                });
            }

            return StatusCode(
                StatusCodes.Status201Created,
                credential);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new
            {
                message = ex.Message
            });
        }
        catch (PhysicalAccessCredentialContentionException)
        {
            return CredentialContention();
        }
        catch (DbUpdateException ex) when (IsCredentialUniqueConflict(ex, false))
        {
            return Conflict(new { message = "Credencial já cadastrada." });
        }
    }

    [HttpPost("student/{studentId:guid}/biometric-replacements")]
    public async Task<IActionResult> ReplaceBiometric(Guid studentId, BiometricReplacementRequest request)
    {
        if (!TryGetIdentity(out var gymId, out var actorUserId))
            return Unauthorized();
        try
        {
            var result = await _credentialService.ReplaceBiometricAsync(gymId, studentId, actorUserId, request);
            if (result is null)
                return NotFound(new { code = "CREDENTIAL_NOT_FOUND", message = "Credencial de origem não encontrada." });

            return StatusCode(result.Value.Replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created,
                result.Value.Receipt);
        }
        catch (ArgumentException)
        {
            return BadRequest(new { code = "INVALID_REPLACEMENT", message = "Intenção de substituição inválida." });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (PhysicalAccessCredentialContentionException)
        {
            return Conflict(new { code = "CREDENTIAL_BUSY", message = "Credencial em atualização. Tente novamente." });
        }
        catch (BiometricReplacementConflictException ex)
        {
            return BiometricConflict(ex.Code);
        }
        catch (DbUpdateException ex) when (IsCredentialUniqueConflict(ex, false))
        {
            return BiometricConflict("REFERENCE_UNAVAILABLE");
        }
    }

    [HttpGet("student/{studentId:guid}")]
    public async Task<IActionResult> GetByStudent(
        Guid studentId)
    {
        if (!TryGetGymId(out var gymId))
            return Unauthorized();

        var credentials =
            await _credentialService
                .ListByStudentAsync(
                    gymId,
                    studentId);

        return Ok(credentials);
    }

    [HttpPost("student/{studentId:guid}/pin")]
    public async Task<IActionResult> IssuePin(
        Guid studentId,
        [FromHeader(Name = "X-Avelri-Audit-Reason")] string? reason = null)
    {
        if (!TryGetIdentity(out var gymId, out var actorUserId))
            return Unauthorized();

        try
        {
            var result = await _credentialService.IssuePinAsync(gymId, studentId, actorUserId, reason);
            return result is null
                ? Conflict(new { message = "Não foi possível emitir o PIN." })
                : Ok(result);
        }
        catch (PhysicalAccessCredentialContentionException)
        {
            return CredentialContention();
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Emissão de PIN indisponível." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (DbUpdateException ex)
            when (IsCredentialUniqueConflict(ex, true))
        {
            // The database unique index resolves concurrent PIN collisions.
            return Conflict(new { message = "PIN ocupado. Tente novamente." });
        }
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> UpdateStatus(
        Guid id,
        UpdatePhysicalAccessCredentialStatusRequest request,
        [FromHeader(Name = "X-Avelri-Audit-Reason")] string? reason = null)
    {
        if (!TryGetIdentity(out var gymId, out var actorUserId))
            return Unauthorized();
        try
        {
            var updated = await _credentialService.UpdateStatusAsync(
                gymId, id, request.IsActive, actorUserId, reason);
            if (!updated)
            {
                return NotFound(new { message = "Credencial de acesso não encontrada." });
            }
            return NoContent();
        }
        catch (BiometricReplacementConflictException ex) when (ex.Code == "CREDENTIAL_SUPERSEDED")
        {
            return BiometricConflict(ex.Code);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (PhysicalAccessCredentialContentionException)
        {
            return CredentialContention();
        }
    }

    private ConflictObjectResult BiometricConflict(string code) =>
        Conflict(new { code, message = code switch
        {
            "STALE_CREDENTIAL" => "A credencial mudou. Atualize a lista antes de confirmar.",
            "CREDENTIAL_SUPERSEDED" => "Uma credencial substituída não pode ser reutilizada.",
            "STUDENT_INELIGIBLE" => "Aluno indisponível para substituição.",
            "INACTIVE_SOURCE" => "A origem inativa exige motivo de perda ou comprometimento.",
            "SAME_REFERENCE" => "Informe uma referência diferente da origem.",
            "REFERENCE_UNAVAILABLE" => "A referência informada não está disponível.",
            _ => "A intenção já está associada a outra operação."
        } });

    private ConflictObjectResult CredentialContention() =>
        Conflict(new { message = "Credencial em atualização. Tente novamente." });

    private static bool IsCredentialUniqueConflict(DbUpdateException exception, bool pin)
    {
        if (exception.InnerException is not PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation } postgres)
            return false;
        return postgres.ConstraintName ==
            "IX_PhysicalAccessCredentials_GymId_ProviderKey_Type_ExternalId~" ||
            (pin && postgres.ConstraintName == "IX_PhysicalAccessCredentials_OnePinPerStudent");
    }

    private bool TryGetIdentity(out Guid gymId, out Guid actorUserId)
    {
        var hasGym = TryGetGymId(out gymId);
        var hasActor = Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            out actorUserId) && actorUserId != Guid.Empty;
        return hasGym && gymId != Guid.Empty && hasActor;
    }

    private bool TryGetGymId(out Guid gymId)
    {
        var gymIdClaim =
            User.FindFirst("gym_id")?.Value;

        return Guid.TryParse(
            gymIdClaim,
            out gymId);
    }
}
