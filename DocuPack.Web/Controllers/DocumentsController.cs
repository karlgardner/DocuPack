using DocuPack.Engine.Management;
using Microsoft.AspNetCore.Mvc;

namespace DocuPack.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DocumentsController : ControllerBase
{
    private readonly KnowledgePackManager _packManager;

    public DocumentsController(KnowledgePackManager packManager)
    {
        _packManager = packManager;
    }

    [HttpGet("{packId}/{fileName}")]
    public IActionResult GetDocument(string packId, string fileName)
    {
        var pack = _packManager.GetPack(packId);
        if (pack is null)
        {
            return NotFound($"Knowledge pack '{packId}' not found.");
        }

        // Prevent path traversal
        string safeFileName = Path.GetFileName(fileName);
        string filePath = Path.Combine(pack.DocsDirectory, safeFileName);

        if (!System.IO.File.Exists(filePath))
        {
            return NotFound($"Document '{safeFileName}' not found in pack '{packId}'.");
        }

        string ext = Path.GetExtension(safeFileName).ToLowerInvariant();
        string contentType = ext switch
        {
            ".pdf" => "application/pdf",
            ".txt" => "text/plain; charset=utf-8",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".doc" => "application/msword",
            _ => "application/octet-stream"
        };

        // Enable inline rendering for PDFs so the browser viewer opens directly
        if (ext == ".pdf")
        {
            Response.Headers.Append("Content-Disposition", $"inline; filename=\"{safeFileName}\"");
        }
        else
        {
            Response.Headers.Append("Content-Disposition", $"attachment; filename=\"{safeFileName}\"");
        }

        // EnableRangeProcessing is required for #page=N browser fragment jumping
        return PhysicalFile(filePath, contentType, enableRangeProcessing: true);
    }
}