namespace web_core_V2.Application.Poetry.Dto;

public sealed record PoetrySentenceDto(
    string Sentence,
    string Author,
    string Name,
    string Theme,
    string Catalog
);
