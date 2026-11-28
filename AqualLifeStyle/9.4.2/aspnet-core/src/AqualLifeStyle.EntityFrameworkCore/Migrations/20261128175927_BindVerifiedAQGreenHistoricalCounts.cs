using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AqualLifeStyle.Migrations
{
    /// <inheritdoc />
    public partial class BindVerifiedAQGreenHistoricalCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ConflictProtectedAt",
                table: "AQGreenHistoricalTreeReviews",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RosterBindingReason",
                table: "AQGreenHistoricalTreeReviews",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RosterBoundAt",
                table: "AQGreenHistoricalTreeReviews",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RosterBoundBy",
                table: "AQGreenHistoricalTreeReviews",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerifiedMemberCount",
                table: "AQGreenHistoricalTreeReviews",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AQGHistory_RosterBinding",
                table: "AQGreenHistoricalTreeReviews",
                sql: "(\"ConflictProtectedAt\" IS NULL OR (\"ConflictProtectedAt\" >= \"OpenedAt\" AND \"CancelledAt\" IS NULL)) AND ((\"VerifiedMemberCount\" IS NULL AND \"RosterBoundBy\" IS NULL AND \"RosterBoundAt\" IS NULL AND \"RosterBindingReason\" IS NULL) OR (\"VerifiedMemberCount\" IS NOT NULL AND \"VerifiedMemberCount\" BETWEEN 1 AND 1000 AND \"RosterDigest\" IS NOT NULL AND \"RosterBoundBy\" IS NOT NULL AND \"RosterBoundBy\" > 0 AND \"RosterBoundAt\" IS NOT NULL AND \"RosterBoundAt\" >= \"OpenedAt\" AND \"RosterBindingReason\" IS NOT NULL AND length(trim(\"RosterBindingReason\")) > 0))");
            if (ActiveProvider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
                migrationBuilder.Sql(ReviewProtection(verifiedCounts: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("""
                    LOCK TABLE public."AQGreenHistoricalTreeReviews" IN ACCESS EXCLUSIVE MODE;
                    DO $body$ BEGIN
                        IF EXISTS (SELECT 1 FROM public."AQGreenHistoricalTreeReviews"
                            WHERE "VerifiedMemberCount" IS NOT NULL OR "ConflictProtectedAt" IS NOT NULL)
                        THEN RAISE EXCEPTION 'Cannot roll back verified historical count or conflict protection evidence'; END IF;
                    END; $body$;
                    """);
                migrationBuilder.Sql(ReviewProtection(verifiedCounts: false));
            }
            migrationBuilder.DropCheckConstraint(
                name: "CK_AQGHistory_RosterBinding",
                table: "AQGreenHistoricalTreeReviews");

            migrationBuilder.DropColumn(
                name: "ConflictProtectedAt",
                table: "AQGreenHistoricalTreeReviews");

            migrationBuilder.DropColumn(
                name: "RosterBindingReason",
                table: "AQGreenHistoricalTreeReviews");

            migrationBuilder.DropColumn(
                name: "RosterBoundAt",
                table: "AQGreenHistoricalTreeReviews");

            migrationBuilder.DropColumn(
                name: "RosterBoundBy",
                table: "AQGreenHistoricalTreeReviews");

            migrationBuilder.DropColumn(
                name: "VerifiedMemberCount",
                table: "AQGreenHistoricalTreeReviews");
        }

        private static string ReviewProtection(bool verifiedCounts) => $$"""
            CREATE OR REPLACE FUNCTION public."ProtectAQGreenHistoricalReview"() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog AS $body$
            BEGIN
                IF TG_OP = 'INSERT' AND TG_TABLE_NAME = 'AQGreenHistoricalMemberReferences' THEN
                    PERFORM 1 FROM public."AQGreenHistoricalTreeReviews" r
                        WHERE r."TenantId" = NEW."TenantId" AND r."Id" = NEW."ReviewId"
                          AND r."CancelledAt" IS NULL AND r."ClearedAt" IS NULL FOR UPDATE;
                    IF FOUND THEN RETURN NEW; END IF;
                ELSIF TG_OP = 'UPDATE' AND TG_TABLE_NAME = 'AQGreenHistoricalTreeReviews' THEN
                    IF OLD."CancelledAt" IS NULL AND OLD."ClearedAt" IS NULL THEN
                        IF OLD."RosterDigest" IS NULL AND NEW."RosterDigest" ~ '^[0-9a-f]{64}$'
                           {{(verifiedCounts ? VerifiedBinding : "AND to_jsonb(NEW) - 'RosterDigest' = to_jsonb(OLD) - 'RosterDigest'")}}
                        THEN RETURN NEW; END IF;
                        {{(verifiedCounts ? ConflictProtection : "")}}
                        IF OLD."ProtectedAt" IS NULL AND NEW."ProtectedAt" IS NOT NULL
                           AND to_jsonb(NEW) - 'ProtectedAt' = to_jsonb(OLD) - 'ProtectedAt'
                        THEN RETURN NEW; END IF;
                        IF OLD."RosterDigest" IS NOT NULL AND OLD."ProtectedAt" IS NOT NULL
                           AND NEW."ClearedAt" IS NOT NULL AND NEW."ClearedAt" >= OLD."ProtectedAt"
                           AND (to_jsonb(NEW) - 'ClearedBy' - 'ClearedAt') = (to_jsonb(OLD) - 'ClearedBy' - 'ClearedAt')
                           AND (SELECT count(*) FROM public."AQGreenHistoricalMemberReferences" r
                                WHERE r."TenantId" = NEW."TenantId" AND r."ReviewId" = NEW."Id") = {{(verifiedCounts ? "COALESCE(OLD.\"VerifiedMemberCount\", OLD.\"ExpectedMembers\")" : "NEW.\"ExpectedMembers\"")}}
                        THEN RETURN NEW; END IF;
                        IF OLD."PlacementCountAtOpen" IS NOT NULL AND OLD."ProtectedAt" IS NULL
                           {{(verifiedCounts ? "AND OLD.\"ConflictProtectedAt\" IS NULL" : "")}}
                           AND NEW."CancelledAt" IS NOT NULL AND NEW."CancellationEvidenceReference" <> OLD."EvidenceReference"
                           AND (to_jsonb(NEW) - 'CancelledAt' - 'CancelledBy' - 'CancellationReason' - 'CancellationEvidenceReference') =
                               (to_jsonb(OLD) - 'CancelledAt' - 'CancelledBy' - 'CancellationReason' - 'CancellationEvidenceReference')
                           AND NOT EXISTS (SELECT 1 FROM public."AQGreenHistoricalMemberReferences" r
                               WHERE r."TenantId" = OLD."TenantId" AND r."ReviewId" = OLD."Id")
                           AND (SELECT count(*) FROM public."AQGreenNetworkPlacements" p
                               WHERE p."TenantId" = OLD."TenantId" AND p."PlacementTreeScopeId" = OLD."ScopeId") = OLD."PlacementCountAtOpen"
                        THEN RETURN NEW; END IF;
                    END IF;
                END IF;
                RAISE EXCEPTION 'Historical review evidence cannot be rewritten or released without its required checks';
            END; $body$;
            """;

        private const string VerifiedBinding = """
            AND OLD."ProtectedAt" IS NULL AND NEW."VerifiedMemberCount" IS NOT NULL
            AND (to_jsonb(NEW) - 'RosterDigest' - 'VerifiedMemberCount' - 'RosterBoundBy' - 'RosterBoundAt' - 'RosterBindingReason') =
                (to_jsonb(OLD) - 'RosterDigest' - 'VerifiedMemberCount' - 'RosterBoundBy' - 'RosterBoundAt' - 'RosterBindingReason')
            AND NOT EXISTS (SELECT 1 FROM public."AQGreenHistoricalMemberReferences" r
                WHERE r."TenantId" = OLD."TenantId" AND r."ReviewId" = OLD."Id")
            AND (OLD."PlacementCountAtOpen" IS NOT NULL OR NEW."VerifiedMemberCount" = OLD."ExpectedMembers")
            AND (OLD."PlacementCountAtOpen" IS NULL OR (SELECT count(*) FROM public."AQGreenNetworkPlacements" p
                WHERE p."TenantId" = OLD."TenantId" AND p."PlacementTreeScopeId" = OLD."ScopeId") = OLD."PlacementCountAtOpen")
            """;

        private const string ConflictProtection = """
            IF OLD."ConflictProtectedAt" IS NULL AND NEW."ConflictProtectedAt" IS NOT NULL
               AND to_jsonb(NEW) - 'ConflictProtectedAt' = to_jsonb(OLD) - 'ConflictProtectedAt'
            THEN RETURN NEW; END IF;
            """;
    }
}
