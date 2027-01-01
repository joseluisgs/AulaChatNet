using System.Text.Json;
using Microsoft.JSInterop;

namespace AulaChatNet.Client.Blazor.Components.Services.Storage;

/// <inheritdoc cref="ILocalStorageService" />
/// <remarks>
///     Calco del <c>LocalStorageService</c> de la Tienda: tres llamadas a
///     <c>localStorage</c> del navegador con JSInterop y JSON de por medio.
/// </remarks>
public class LocalStorageService(IJSRuntime jsRuntime) : ILocalStorageService {
    /// <summary>
    ///     Opciones del JSON de la sesion: indiferentes a las mayusculas,
    ///     para que un JSON escrito a mano o de otra version siga leyendose.
    /// </summary>
    private static readonly JsonSerializerOptions Opciones = new() { PropertyNameCaseInsensitive = true };

    /// <inheritdoc cref="ILocalStorageService.SetItemAsync{T}(string, T)" />
    public async Task SetItemAsync<T>(string key, T value) {
        string json = JsonSerializer.Serialize(value, Opciones);

        // BL0016 (.NET 11): la interop JS va protegida con try/catch; si el
        // navegador ya no está (circuito caído o pestaña cerrada) no hay nada
        // que guardar
        try {
            await jsRuntime.InvokeVoidAsync("localStorage.setItem", key, json);
        } catch (JSException) {
            // Mejor esfuerzo: la sesión no se persiste, pero nada se rompe
        }
    }

    /// <inheritdoc cref="ILocalStorageService.GetItemAsync{T}(string)" />
    public async Task<T?> GetItemAsync<T>(string key) {
        string? json;

        // BL0016 (.NET 11): sin navegador no hay sesión que leer, y se
        // responde "no hay nada" (mismo veredicto que un JSON ilegible)
        try {
            json = await jsRuntime.InvokeAsync<string?>("localStorage.getItem", key);
        } catch (JSException) {
            return default;
        }

        if (string.IsNullOrEmpty(json)) {
            return default;
        }

        try {
            return JsonSerializer.Deserialize<T>(json, Opciones);
        } catch (JsonException) {
            // Un JSON tocado a mano (o de otra versión) no puede romper nada:
            // se responde "no hay nada" y la app vuelve a preguntar
            return default;
        }
    }

    /// <inheritdoc cref="ILocalStorageService.RemoveItemAsync(string)" />
    public async Task RemoveItemAsync(string key) {
        // BL0016 (.NET 11): si el navegador ya no está, la clave tampoco
        // queda viva en ningún sitio
        try {
            await jsRuntime.InvokeVoidAsync("localStorage.removeItem", key);
        } catch (JSException) {
            // Nada que borrar donde ya no hay navegador
        }
    }

    /// <inheritdoc cref="ILocalStorageService.ClearAsync" />
    public async Task ClearAsync() {
        // BL0016 (.NET 11): mismo guardián que arriba, para el borrado total
        try {
            await jsRuntime.InvokeVoidAsync("localStorage.clear");
        } catch (JSException) {
            // Nada que vaciar donde ya no hay navegador
        }
    }
}
