using System.Text.Json.Serialization;

namespace AulaChatNet.Shared.Errors;

/// <summary>
///     Error de dominio del chat: un fallo PREVISTO por las reglas del negocio,
///     con su mensaje ya escrito en español para quien usa la aplicación.
///     <remarks>
///         Convención del proyecto: en pantalla nunca aparece el tipo de una
///         excepción. Aquí el error ES un dato con nombre propio
///         (<see cref="NotFoundError" />, <see cref="ConflictError" />...), no un
///         texto suelto: el cliente puede decidir el flujo según el TIPO — por
///         ejemplo, un <see cref="ConnectionError" /> hace reintentar mientras
///         que un <see cref="ValidationError" /> hace volver a preguntar el nick—.
///         Jerarquía <c>closed</c>: fuera de este ensamblado no se pueden añadir
///         hojas de error, así que el compilador conoce TODO el árbol y exige que
///         cada <c>switch</c> sobre un <c>DomainError</c> las cubra todas. Cada
///         hoja es <c>sealed</c>: sin subclases que oculten casos por el camino.
///         <para>
///             <b>Por qué lleva atributos JSON:</b> el error viaja por la red
///             dentro del <c>Result</c> que devuelve el hub. Al ser
///             <c>closed</c> la jerarquía es FINITA, así que se puede declarar
///             aquí mismo y System.Text.Json reconstruye la hoja exacta a partir
///             de su discriminador (<c>tipo</c>): sin él, solo leería el texto y
///             el cliente no podría distinguir "nick ocupado" de "sin red".
///         </para>
///         <para>
///             El <c>ToString</c> lo sintetiza el propio <c>record</c> en cada
///             hoja (<c>NotFoundError { Message = ... }</c>), que ya antepone el
///             nombre del tipo: no hace falta reescribirlo.
///         </para>
///     </remarks>
/// </summary>
/// <param name="Message">Mensaje para el usuario (ya traducido, nunca un tipo de excepción).</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "tipo")]
[JsonDerivedType(typeof(NotFoundError), "notFound")]
[JsonDerivedType(typeof(ValidationError), "validation")]
[JsonDerivedType(typeof(ConflictError), "conflict")]
[JsonDerivedType(typeof(BusinessRuleError), "businessRule")]
[JsonDerivedType(typeof(ConnectionError), "connection")]
public closed record DomainError(string Message);

/// <summary>
///     Algo pedido no existe: canal desconocido, mensaje que ya no está en la
///     sala o destinatario ausente.
/// </summary>
/// <param name="Message">Explicación para el usuario.</param>
public sealed record NotFoundError(string Message) : DomainError(Message);

/// <summary>
///     Dato entrante que no pasa la validación: nick, texto o emoji inválidos.
/// </summary>
/// <param name="Message">Explicación para el usuario.</param>
public sealed record ValidationError(string Message) : DomainError(Message);

/// <summary>
///     Choque con el estado actual del servidor: el nick ya lo tiene otra persona.
/// </summary>
/// <param name="Message">Explicación para el usuario.</param>
public sealed record ConflictError(string Message) : DomainError(Message);

/// <summary>
///     Regla del negocio que prohíbe la operación aunque todos los datos sean
///     válidos: cuota de ráfagas superada, edición de un mensaje ajeno o privado
///     dirigido a uno mismo.
/// </summary>
/// <param name="Message">Explicación para el usuario.</param>
public sealed record BusinessRuleError(string Message) : DomainError(Message);

/// <summary>
///     El servidor no se pudo alcanzar. Es la traducción en <c>Result</c> del
///     viejo <c>HayServidor = false</c>: el cliente que la recibe REINTENTA en
///     lugar de volver a preguntar el nick, porque la culpa no la tiene el nombre.
///     <remarks>
///         Se fabrica en el CLIENTE al capturar la excepción de red: para quien
///         usa el chat, "no hay servidor" es un resultado esperado con el que
///         decidir el siguiente paso, no una excepción que propagar.
///     </remarks>
/// </summary>
/// <param name="Message">Explicación para el usuario.</param>
public sealed record ConnectionError(string Message) : DomainError(Message);
