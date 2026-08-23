// Conventional Commits, checked on every pull request. The config package is a real devDependency
// in package.json -- a lint gate referencing a package nobody installed fails red on every pull
// request, which is worse than no gate at all.
module.exports = {
  extends: ["@commitlint/config-conventional"],
  rules: {
    // Off deliberately. Subjects here routinely start with a C# identifier or an
    // analyzer rule id (SK0001, ResultEndpoint, ICurrentUser, JObject), which the
    // default rule reads as pascal-case or upper-case shouting. Every other
    // conventional-commit rule stays on.
    "subject-case": [0],
  },
};
