using System.ComponentModel.DataAnnotations;

namespace Veimen_API.Models.Dtos;

// Nuevo orden de los casos activos de un cliente: `Ids` en el orden deseado (posición 1..N).
public class EmailEvaluationReorderRequest
{
    [Range(1, int.MaxValue, ErrorMessage = "El cliente es obligatorio.")]
    public int ClientId { get; set; }

    [Required]
    [MinLength(1, ErrorMessage = "Debe enviar al menos un caso.")]
    public List<long> Ids { get; set; } = new();
}
