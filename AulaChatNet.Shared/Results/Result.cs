namespace AulaChatNet.Shared.Results;

/// <summary>
///     Resultado de una operación del chat: un valor <typeparamref name="T" /> o un
///     error <typeparamref name="E" />, nunca ambos.
///     <remarks>
///         Union type nativo de C# 15: TODO el tipo cabe en una línea y no hay
///         ninguna librería de por medio. Se crea con conversión implícita
///         (<c>return valor;</c> / <c>return error;</c>) y se lee con un
///         <c>switch</c> expresión por tipos, sin rama <c>default</c>: el
///         compilador comprueba que se cubren los dos casos y, con
///         <c>TreatWarningsAsErrors</c>, una hoja de error nueva obliga a repasar
///         todos los <c>switch</c> que la lean (CS8509).
///         Los dos tipos deben ser distinguibles: si <typeparamref name="T" /> y
///         <typeparamref name="E" /> fueran el mismo, el <c>switch</c> no sabría a
///         cuál ir.
///     </remarks>
/// </summary>
/// <typeparam name="T">Caso de éxito: el valor que devuelve la operación.</typeparam>
/// <typeparam name="E">Caso de error: normalmente un <c>DomainError</c>.</typeparam>
public union Result<T, E>(T, E);
