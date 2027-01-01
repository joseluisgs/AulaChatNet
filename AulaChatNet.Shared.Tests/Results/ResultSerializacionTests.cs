using System.Text.Json;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Results;
using FluentAssertions;

namespace AulaChatNet.Shared.Tests.Results;

/// <summary>
///     Prueba de la FRANJA del <c>Result</c> por la red: el union viaja como
///     retorno de un método del <c>ChatHub</c> y vuelve al cliente invocado con
///     <c>InvokeAsync&lt;Result&lt;bool, DomainError&gt;&gt;</c>.
///     <remarks>
///         SignalR serializa con <c>JsonSerializerDefaults.Web</c> (camelCase),
///         así que aquí se usa EXACTAMENTE esa configuración: si el ida y vuelta
///         cuadra aquí, cuadra en el hub de verdad —y los tests end-to-end con
///         Kestrel lo confirman encima de la red real.
///     </remarks>
/// </summary>
[TestFixture]
public class ResultSerializacionTests {
    /// <summary>Mismas opciones que usa el protocolo JSON de SignalR.</summary>
    private static readonly JsonSerializerOptions OpcionesSignalR = new(JsonSerializerDefaults.Web);

    #region Éxito

    [Test]
    public void Exito_DespuesDeSerializar_SigueSiendoElCasoExito() {
        // Arrange
        Result<bool, DomainError> original = true;

        // Act
        string json = JsonSerializer.Serialize(original, OpcionesSignalR);
        Result<bool, DomainError> vuelta = JsonSerializer.Deserialize<Result<bool, DomainError>>(
            json, OpcionesSignalR)!;

        // Assert: el switch lo resuelve por el TIPO, no por el texto.
        // Ojo: rama `bool` (tipo) y no `true` (valor): el caso de éxito es el
        // TIPO entero, porque un Result<bool, E> que nunca devuelve false no
        // necesita distinguir los dos valores — y el compilador, si no, exige la
        // rama false (CS8509).
        string veredicto = vuelta switch {
            bool => "ok",
            DomainError error => error.Message
        };

        veredicto.Should().Be("ok");
    }

    #endregion

    #region Error

    [Test]
    public void Error_DespuesDeSerializarConservaElTipoDeError() {
        // Arrange: el cliente debe poder distinguir "nick ocupado" de "sin red"
        Result<bool, DomainError> original = new ConflictError("Ya hay un Ana en #general");

        // Act
        string json = JsonSerializer.Serialize(original, OpcionesSignalR);
        Result<bool, DomainError> vuelta = JsonSerializer.Deserialize<Result<bool, DomainError>>(
            json, OpcionesSignalR)!;

        // Assert: el TIPO llega entero, que es lo que decide el flujo del cliente
        string veredicto = vuelta switch {
            bool => "ok",
            ConflictError => "conflicto",
            ConnectionError => "sin-servidor",
            DomainError => "otro-error"
        };

        veredicto.Should().Be("conflicto");
    }

    [Test]
    public void Error_DespuesDeSerializarConservaElMensaje() {
        // Arrange
        Result<bool, DomainError> original = new ConnectionError("no responde en esa dirección");

        // Act
        string json = JsonSerializer.Serialize(original, OpcionesSignalR);
        Result<bool, DomainError> vuelta = JsonSerializer.Deserialize<Result<bool, DomainError>>(
            json, OpcionesSignalR)!;

        // Assert
        string mensaje = vuelta switch {
            bool => throw new SystemException("no debería ser éxito"),
            DomainError error => error.Message
        };

        mensaje.Should().Be("no responde en esa dirección");
    }

    #endregion

    #region Tipos de error

    [Test]
    public void ToString_DeCadaHoja_AnteponeElNombreDelTipo() {
        // Arrange & Act & Assert: el log distingue el tipo sin abrir el texto.
        // Es el ToString que sintetiza el propio record en cada hoja.
        new NotFoundError("El canal #x no existe").ToString()
            .Should().StartWith("NotFoundError");

        new ValidationError("El texto no puede estar vacío").ToString()
            .Should().StartWith("ValidationError");

        new ConflictError("Nick ocupado").ToString()
            .Should().StartWith("ConflictError");

        new BusinessRuleError("Espera un momento antes de volver a enviar").ToString()
            .Should().StartWith("BusinessRuleError");

        new ConnectionError("Sin servidor").ToString()
            .Should().StartWith("ConnectionError");
    }

    #endregion
}
