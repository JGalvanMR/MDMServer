// Validators/SendCommandValidator.cs — reemplazar completo
using FluentValidation;
using MDMServer.Core;
using MDMServer.DTOs.Command;
using Microsoft.Extensions.Options;

namespace MDMServer.Validators;

public class SendCommandValidator : AbstractValidator<SendCommandRequest>
{
    // Solo estos dos requieren confirm:true
    private static readonly HashSet<string> RequireConfirm = new()
    {
        MdmConstants.CommandTypes.RebootDevice,
        MdmConstants.CommandTypes.WipeData
    };

    private readonly CommandSchemaMode _schemaMode;
    private readonly ILogger<SendCommandValidator>? _logger;

    public SendCommandValidator(
        IOptions<CommandSchemaOptions>? schemaOptions = null,
        ILogger<SendCommandValidator>? logger = null)
    {
        _schemaMode = schemaOptions?.Value.Mode ?? CommandSchemaMode.Warn;
        _logger = logger;

        RuleFor(x => x.DeviceId)
            .NotEmpty().WithMessage("DeviceId es requerido.")
            .MaximumLength(100);

        RuleFor(x => x.CommandType)
            .NotEmpty().WithMessage("CommandType es requerido.")
            .Must(t => MdmConstants.CommandTypes.All.Contains(t))
            .WithMessage(
                $"CommandType inválido. Valores válidos: " +
                $"{string.Join(", ", MdmConstants.CommandTypes.All)}");

        RuleFor(x => x.Priority)
            .InclusiveBetween(1, 10)
            .WithMessage("Priority debe estar entre 1 y 10.")
            .When(x => x.Priority.HasValue);

        RuleFor(x => x.ExpiresInMinutes)
            .GreaterThan(0).WithMessage("ExpiresInMinutes debe ser mayor a 0.")
            .LessThanOrEqualTo(10080).WithMessage("Máximo 7 días (10080 min).")
            .When(x => x.ExpiresInMinutes.HasValue);

        // Parameters: tamaño acotado y JSON válido (el cliente Android los parsea como JSON).
        RuleFor(x => x.Parameters)
            .MaximumLength(MaxParametersLength)
            .WithMessage($"Parameters excede {MaxParametersLength} caracteres.")
            .Must(BeValidJson)
            .WithMessage("Parameters debe ser JSON válido.")
            .When(x => !string.IsNullOrWhiteSpace(x.Parameters));

        // Solo REBOOT_DEVICE y WIPE_DATA requieren {"confirm":true}
        RuleFor(x => x.Parameters)
            .Must(ContainsConfirmTrue)
            .WithMessage(
                "Los comandos REBOOT_DEVICE y WIPE_DATA requieren " +
                "{\"confirm\":true} en Parameters.")
            .When(x => RequireConfirm.Contains(x.CommandType));

        // Esquema de parámetros por comando (CommandCatalog). En modo Warn solo se registra: así se detectan
        // los usos que hoy no cumplen antes de empezar a rechazarlos.
        if (_schemaMode != CommandSchemaMode.Off)
        {
            RuleFor(x => x).Custom((request, context) =>
            {
                if (!MdmConstants.CommandTypes.All.Contains(request.CommandType)) return;

                var problems = CommandCatalog.Validate(request.CommandType, request.Parameters);
                if (problems.Count == 0) return;

                if (_schemaMode == CommandSchemaMode.Enforce)
                {
                    foreach (var problem in problems) context.AddFailure("Parameters", problem);
                }
                else
                {
                    // Los mensajes no incluyen valores, solo nombres de parámetros.
                    _logger?.LogWarning(
                        "Parámetros de {CommandType} fuera de esquema (modo Warn, se acepta): {Problems}",
                        request.CommandType, string.Join(" ", problems));
                }
            });
        }
    }

    private const int MaxParametersLength = 16_384;

    private static bool BeValidJson(string? parameters)
    {
        try { using var _ = System.Text.Json.JsonDocument.Parse(parameters!); return true; }
        catch { return false; }
    }

    private static bool ContainsConfirmTrue(string? parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters)) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(parameters);
            return doc.RootElement.TryGetProperty("confirm", out var confirm)
                   && confirm.GetBoolean();
        }
        catch { return false; }
    }
}