using System;
using System.IO;
using Android.Content;
using Android.Provider;
using Unlimotion.Services;
using Uri = Android.Net.Uri;

namespace Unlimotion.Android;

internal sealed class AndroidDiagnosticFile(string location) : IDiagnosticFile
{
    private readonly ContentResolver resolver = global::Android.App.Application.Context.ContentResolver!;
    private readonly Uri tree = Uri.Parse(location) ?? throw new IOException();
    private Uri? document;

    public Stream? Read()
    {
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree));
        using var items = resolver.Query(children!, ["document_id", "_display_name"], null, null, null)
            ?? throw new IOException();
        while (items.MoveToNext())
        {
            if (items.GetString(1) != LocalDiagnostics.FileName) continue;
            document = DocumentsContract.BuildDocumentUriUsingTree(tree, items.GetString(0));
            return resolver.OpenInputStream(document!) ?? throw new IOException();
        }
        return null;
    }

    public Stream Write()
    {
        var root = DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree));
        document ??= DocumentsContract.CreateDocument(resolver, root!, "application/octet-stream", LocalDiagnostics.FileName)
            ?? throw new IOException();
        return resolver.OpenOutputStream(document, "wt") ?? throw new IOException();
    }
}
