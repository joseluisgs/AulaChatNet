using AulaChatNet.Client.Terminal.Servicios;
using AulaChatNet.Shared.Configuracion;
using AulaChatNet.Shared.Dtos;
using AulaChatNet.Shared.Errors;
using AulaChatNet.Shared.Results;
using FluentAssertions;

namespace AulaChatNet.Client.Terminal.Tests.Servicios;

/// <summary>
///     Suite de tests para ClienteChat: los caminos que NO necesitan servidor.
///     El diferencial nuevo del contrato es QUÉ TIPO de error devuelve: de eso
///     depende que el arranque repregunte el nick o conserve el que ya se
///     escribió — un <c>ConnectionError</c> no es culpa del nick.
/// </summary>
[TestFixture]
public class ClienteChatTests {
    [Test]
    public async Task ConectarAsync_SinServidor_DevuelveFalloDeRedSinTiposDeExcepcion() {
        // Arrange: nadie escucha en ese puerto → la conexión se rechaza al instante
        var chat = new ChatConfig { Canales = ["#general"] };
        using var cliente = new ClienteChat("http://127.0.0.1:59999/hubs/chat", chat);

        // Act
        Result<bool, DomainError> resultado = await cliente.ConectarAsync("Ana", "#general");

        // Assert: QUÉ falló viaja tipado (no hay servidor → no se repregunta el nick)
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConnectionError>();
        fallo.Message.Should()
            .Contain("No se pudo conectar con el servidor")
            .And.NotContain("Exception");

        cliente.EstadoValor.Should().Be(EstadoConexion.Desconectado);
    }

    [Test]
    public async Task ConectarAsync_ServidorRechazaElNick_DevuelveRechazoConServidor() {
        // Arrange: servidor de prueba mínimo que siempre rechaza el alta
        await using ServidorDePrueba servidor = await ServidorDePrueba.CrearAsync();
        var chat = new ChatConfig { Canales = ["#general"] };
        using var cliente = new ClienteChat($"{servidor.Url}/hubs/chat", chat);

        // Act
        Result<bool, DomainError> resultado = await cliente.ConectarAsync("Ana", "#general");

        // Assert: el servidor RESPONDIÓ con un conflicto de nick (aquí sí toca
        // repreguntar el nick, justo lo contrario que en el test anterior)
        if (resultado is not DomainError fallo) throw new InvalidOperationException("Se esperaba un error");
        fallo.Should().BeOfType<ConflictError>();

        // El texto del servidor se traslada tal cual (eso sí, ya sin excepciones)
        fallo.Message.Should().Be("Ya hay un Ana en #general");

        cliente.EstadoValor.Should().Be(EstadoConexion.Desconectado);
    }
}
