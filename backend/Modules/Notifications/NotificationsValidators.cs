using FluentValidation;
using TecnmInventario.Api.Common.Notifications;

namespace TecnmInventario.Api.Modules.Notifications;

public class GetNotificationsValidator : AbstractValidator<GetNotificationsQuery>
{
    public GetNotificationsValidator()
    {
        RuleFor(x => x.PageNumber).GreaterThanOrEqualTo(1).WithMessage("La página debe ser mayor o igual a 1.");
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100).WithMessage("El tamaño de página debe estar entre 1 y 100.");
        RuleFor(x => x.Type)
            .Must(t => NotificationTypes.All.Contains(t!.Trim()))
            .WithMessage("El tipo de notificación especificado no es válido.")
            .When(x => !string.IsNullOrWhiteSpace(x.Type));
    }
}

public class GetUnreadCountValidator : AbstractValidator<GetUnreadCountQuery>
{
    public GetUnreadCountValidator() { }
}

public class MarkNotificationReadValidator : AbstractValidator<MarkNotificationReadCommand>
{
    public MarkNotificationReadValidator()
    {
        RuleFor(x => x.NotificationId).GreaterThan(0).WithMessage("Debe indicar la notificación.");
    }
}

public class ReadAllNotificationsValidator : AbstractValidator<ReadAllNotificationsCommand>
{
    public ReadAllNotificationsValidator()
    {
        RuleFor(x => x.Type)
            .Must(t => NotificationTypes.All.Contains(t!.Trim()))
            .WithMessage("El tipo de notificación especificado no es válido.")
            .When(x => !string.IsNullOrWhiteSpace(x.Type));
    }
}
