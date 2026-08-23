import { defineConfig } from "@openapi-codegen/cli";
import { generateSchemaTypes, generateFetchers } from "@openapi-codegen/typescript";

export default defineConfig({
  shokunin: {
    from: {
      source: "file",
      relativePath: "tools/codegen/openapi.json",
    },
    outputDir: "clients/typescript",
    to: async (context) => {
      const filenamePrefix = "shokunin";
      const { schemasFiles } = await generateSchemaTypes(context, { filenamePrefix });
      await generateFetchers(context, { filenamePrefix, schemasFiles });
    },
  },
});
