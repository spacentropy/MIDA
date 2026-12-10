using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Mida.Store;

namespace Mida.Tests;

public sealed class ReferenceAssemblyHashTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("mida-tests-").FullName;

    public void Dispose() => Directory.Delete(temp, recursive: true);

    [Test]
    public async Task HashesAllRuntimeAssembliesIncludingWideHeapsAndTables()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var wideStringHeap = false;
        var wideBlobHeap = false;
        var wideTable = false;
        var count = 0;

        foreach (var dll in Directory.EnumerateFiles(runtimeDir, "*.dll"))
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (!pe.HasMetadata)
            {
                continue;
            }

            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                continue;
            }

            wideStringHeap |= reader.GetHeapSize(HeapIndex.String) >= 1 << 16;
            wideBlobHeap |= reader.GetHeapSize(HeapIndex.Blob) >= 1 << 16;
            wideTable |= reader.GetTableRowCount(TableIndex.MethodDef) >= 1 << 15
                || reader.GetTableRowCount(TableIndex.MemberRef) >= 1 << 15
                || reader.GetTableRowCount(TableIndex.CustomAttribute) >= 1 << 16;

            var hash = ReferenceAssemblyHash.Compute(dll);
            await Assert.That(hash.Length).IsEqualTo(64);
            await Assert.That(ReferenceAssemblyHash.Compute(dll)).IsEqualTo(hash);
            count++;
        }

        await Assert.That(count).IsGreaterThan(10);
        await Assert.That(wideStringHeap).IsTrue();
        await Assert.That(wideBlobHeap).IsTrue();
        await Assert.That(wideTable).IsTrue();
    }

    [Test]
    public async Task MasksFileVersionInformationalVersionAndMvid()
    {
        var first = WriteAssembly("first.dll", new Version(1, 0, 0, 0), Guid.NewGuid(), "1.0.0.0", "1.0.0+aaa", "Title", "Foo");
        var second = WriteAssembly("second.dll", new Version(1, 0, 0, 0), Guid.NewGuid(), "9.8.7.6", "1.0.0+muchlongercommitsha1234567890", "Title", "Foo");

        await Assert.That(OutputCache.Hash(first)).IsNotEqualTo(OutputCache.Hash(second));
        await Assert.That(ReferenceAssemblyHash.Compute(first)).IsEqualTo(ReferenceAssemblyHash.Compute(second));
    }

    [Test]
    public async Task DetectsAssemblyVersionApiAndUnmaskedAttributeChanges()
    {
        var mvid = Guid.NewGuid();
        var baseline = ReferenceAssemblyHash.Compute(WriteAssembly("base.dll", new Version(1, 0, 0, 0), mvid, "1.0.0.0", "1.0.0", "Title", "Foo"));
        var differentVersion = ReferenceAssemblyHash.Compute(WriteAssembly("ver.dll", new Version(2, 0, 0, 0), mvid, "1.0.0.0", "1.0.0", "Title", "Foo"));
        var differentApi = ReferenceAssemblyHash.Compute(WriteAssembly("api.dll", new Version(1, 0, 0, 0), mvid, "1.0.0.0", "1.0.0", "Title", "Bar"));
        var differentAttr = ReferenceAssemblyHash.Compute(WriteAssembly("attr.dll", new Version(1, 0, 0, 0), mvid, "1.0.0.0", "1.0.0", "OtherTitle", "Foo"));

        await Assert.That(differentVersion).IsNotEqualTo(baseline);
        await Assert.That(differentApi).IsNotEqualTo(baseline);
        await Assert.That(differentAttr).IsNotEqualTo(baseline);
    }

    private string WriteAssembly(
        string fileName,
        Version assemblyVersion,
        Guid mvid,
        string fileVersion,
        string informationalVersion,
        string title,
        string typeName)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Sample.dll"), metadata.GetOrAddGuid(mvid), default, default);
        var assembly = metadata.AddAssembly(
            metadata.GetOrAddString("Sample"),
            assemblyVersion,
            default,
            default,
            default,
            AssemblyHashAlgorithm.Sha1);

        var corlib = metadata.AddAssemblyReference(
            metadata.GetOrAddString("System.Runtime"),
            new Version(8, 0, 0, 0),
            default,
            default,
            default,
            default);
        var objectType = metadata.AddTypeReference(corlib, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));

        metadata.AddTypeDefinition(
            default,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class,
            metadata.GetOrAddString("Sample"),
            metadata.GetOrAddString(typeName),
            objectType,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        var stringCtorSig = new BlobBuilder();
        new BlobEncoder(stringCtorSig).MethodSignature(isInstanceMethod: true).Parameters(1, r => r.Void(), p => p.AddParameter().Type().String());
        var stringCtorSigHandle = metadata.GetOrAddBlob(stringCtorSig);

        void AddStringAttribute(string attributeName, string value)
        {
            var attrType = metadata.AddTypeReference(corlib, metadata.GetOrAddString("System.Reflection"), metadata.GetOrAddString(attributeName));
            var ctor = metadata.AddMemberReference(attrType, metadata.GetOrAddString(".ctor"), stringCtorSigHandle);
            var blob = new BlobBuilder();
            blob.WriteUInt16(1);
            blob.WriteSerializedString(value);
            blob.WriteUInt16(0);
            metadata.AddCustomAttribute(assembly, ctor, metadata.GetOrAddBlob(blob));
        }

        AddStringAttribute("AssemblyFileVersionAttribute", fileVersion);
        AddStringAttribute("AssemblyInformationalVersionAttribute", informationalVersion);
        AddStringAttribute("AssemblyTitleAttribute", title);

        var peBuilder = new ManagedPEBuilder(
            PEHeaderBuilder.CreateLibraryHeader(),
            new MetadataRootBuilder(metadata),
            new BlobBuilder());
        var peBlob = new BlobBuilder();
        peBuilder.Serialize(peBlob);

        var path = Path.Combine(temp, fileName);
        using var stream = File.Create(path);
        peBlob.WriteContentTo(stream);
        return path;
    }
}
