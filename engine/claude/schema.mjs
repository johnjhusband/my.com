// Converts the small JSON-Schema subset the host's tools use (string, integer, number, boolean, enum, arrays, objects)
// into a zod raw shape, which is what the Claude Agent SDK's tool() wants. Unknown constructs degrade to z.any().
/**
 * @param {object} z The zod namespace.
 * @param {object} [schema] JSON-schema fragment for one property.
 * @returns {object} The matching zod type (with description when given); z.any() for unsupported constructs.
 */
export function propertyToZod(z, schema = {}) {
  let node;
  if (Array.isArray(schema.enum) && schema.enum.length && schema.enum.every(v => typeof v === "string")) node = z.enum(schema.enum);
  else switch (schema.type) {
    case "string": node = z.string(); break;
    case "integer": node = z.number().int(); break;
    case "number": node = z.number(); break;
    case "boolean": node = z.boolean(); break;
    case "array": node = z.array(propertyToZod(z, schema.items ?? {})); break;
    case "object": node = z.object(jsonSchemaToZod(z, schema)).passthrough(); break;
    default: node = z.any();
  }
  return schema.description ? node.describe(schema.description) : node;
}

/**
 * @param {object} z The zod namespace.
 * @param {{properties?:object, required?:string[]}} [parameters] JSON-schema object for a tool's parameters.
 * @returns {object} A zod raw shape; properties not listed in `required` are optional.
 */
export function jsonSchemaToZod(z, parameters = {}) {
  const required = new Set(parameters.required ?? []);
  const shape = {};
  for (const [name, schema] of Object.entries(parameters.properties ?? {})) {
    const node = propertyToZod(z, schema);
    shape[name] = required.has(name) ? node : node.optional();
  }
  return shape;
}
