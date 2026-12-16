using FluentValidation;

namespace TecnmInventario.Api.Modules.Auth;

public class LocalPasswordLoginValidator : AbstractValidator<LocalPasswordLoginCommand>
{
    public LocalPasswordLoginValidator()
    {
        RuleFor(x => x.Password)
            .NotEmpty().WithMessage("Escribe la contraseña.")
            .MaximumLength(200).WithMessage("La contraseña es demasiado larga.");
    }
}
