using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0007Tests
{
    [Fact]
    public async Task ValueGeneratedOnAdd_is_reported()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Shokunin.Persistence.Sample
            {
                public class Model
                {
                    public void Configure(PropertyBuilder property)
                    {
                        property.{|#0:ValueGeneratedOnAdd|}();
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'ValueGeneratedOnAdd()' asks the database to generate the key"));
    }

    [Fact]
    public async Task ValueGeneratedOnAddOrUpdate_is_reported()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Shokunin.Persistence.Sample
            {
                public class Model
                {
                    public void Configure(PropertyBuilder property)
                    {
                        property.{|#0:ValueGeneratedOnAddOrUpdate|}();
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'ValueGeneratedOnAddOrUpdate()' asks the database to generate the key"));
    }

    [Fact]
    public async Task Provider_key_generation_extensions_are_reported()
    {
        // UseIdentityColumn, UseSerialColumn, and UseHiLo are extension methods rather than instance
        // methods on the builder, so this also proves the ReducedFrom path of the namespace gate.
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Shokunin.Persistence.Sample
            {
                public class Model
                {
                    public void Configure(PropertyBuilder property)
                    {
                        property.{|#0:UseIdentityColumn|}();
                        property.{|#1:UseSerialColumn|}();
                        property.{|#2:UseHiLo|}();
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'UseIdentityColumn()' asks the database to generate the key"),
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(1)
                .WithArguments("'UseSerialColumn()' asks the database to generate the key"),
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(2)
                .WithArguments("'UseHiLo()' asks the database to generate the key"));
    }

    [Fact]
    public async Task ValueGeneratedNever_is_not_reported()
    {
        // The fix, not the violation. If this ever goes red the rule has become unusable: there is
        // no other way to tell EF to persist a domain-minted key as given.
        const string source = """
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Shokunin.Persistence.Sample
            {
                public class Model
                {
                    public void Configure(PropertyBuilder property)
                    {
                        property.ValueGeneratedNever().HasMaxLength(200);
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(source);
    }

    [Fact]
    public async Task A_first_party_method_sharing_the_name_is_not_reported()
    {
        // The rule is about EF Core's API, not about a name. A method declared outside
        // Microsoft.EntityFrameworkCore is nothing this rule has an opinion on, however it is spelled.
        const string source = """
            namespace Shokunin.Persistence.Sample
            {
                public class Sequences
                {
                    public void UseHiLo() { }

                    public void Configure()
                    {
                        UseHiLo();
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(source);
    }

    [Fact]
    public async Task An_ObjectId_BsonId_member_is_reported()
    {
        const string source = """
            using MongoDB.Bson;
            using MongoDB.Bson.Serialization.Attributes;

            namespace Shokunin.Persistence.Sample
            {
                public sealed class TransitionDocument
                {
                    [BsonId]
                    public ObjectId {|#0:Id|} { get; set; }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'Id' is the [BsonId] of this document and is typed 'MongoDB.Bson.ObjectId', which the server assigns on insert"));
    }

    [Fact]
    public async Task An_ObjectId_member_without_BsonId_is_reported()
    {
        // [BsonId] is the most pointed case, not the only one: an ObjectId member is a
        // store-assigned value wherever it sits in the document.
        const string source = """
            using MongoDB.Bson;

            namespace Shokunin.Persistence.Sample
            {
                public sealed class TransitionDocument
                {
                    public ObjectId {|#0:Correlation|} { get; set; }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'Correlation' is a persisted member typed 'MongoDB.Bson.ObjectId', which the server assigns on insert"));
    }

    [Fact]
    public async Task A_nullable_ObjectId_member_is_reported()
    {
        const string source = """
            using MongoDB.Bson;

            namespace Shokunin.Persistence.Sample
            {
                public sealed class TransitionDocument
                {
                    public ObjectId? {|#0:Id|} { get; set; }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(
            source,
            new DiagnosticResult("SK0007", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("'Id' is a persisted member typed 'MongoDB.Bson.ObjectId', which the server assigns on insert"));
    }

    [Fact]
    public async Task A_domain_minted_Guid_BsonId_member_is_not_reported()
    {
        // The shape ADR-0030 asks for: the [BsonId] holds the PseudoKey's Guid, so Mongo writes down
        // the value the domain already minted instead of generating an ObjectId of its own.
        const string source = """
            using System;
            using MongoDB.Bson.Serialization.Attributes;

            namespace Shokunin.Persistence.Sample
            {
                public sealed class TransitionDocument
                {
                    [BsonId]
                    public Guid Id { get; set; }

                    [BsonElement("seq")]
                    public long Seq { get; set; }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(source);
    }

    [Fact]
    public async Task A_local_ObjectId_is_not_reported()
    {
        // Reading someone else's ObjectId in local code is not persisted identity. Only a declared
        // member is, which is what keeps this rule off code that merely interoperates with Mongo.
        const string source = """
            using MongoDB.Bson;

            namespace Shokunin.Persistence.Sample
            {
                public sealed class Reader
                {
                    public string Describe(ObjectId incoming)
                    {
                        ObjectId local = incoming;
                        return local.ToString();
                    }
                }
            }
            """;

        await AnalyzerTestHarness.VerifyIdentity(source);
    }
}
