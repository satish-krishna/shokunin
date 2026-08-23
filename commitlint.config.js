// Conventional Commits, checked on every pull request. The config package is a real devDependency
// in package.json -- a lint gate referencing a package nobody installed fails red on every pull
// request, which is worse than no gate at all.
module.exports = { extends: ["@commitlint/config-conventional"] };
