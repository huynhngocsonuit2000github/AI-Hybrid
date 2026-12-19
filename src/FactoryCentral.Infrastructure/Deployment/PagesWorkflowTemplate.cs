namespace FactoryCentral.Infrastructure.Deployment;

public static class PagesWorkflowTemplate
{
    public static void Validate(PagesRecipe recipe)
    {
        DeploymentPolicy.Require(DeploymentPolicy.SafePath(recipe.Directory, dot: true) &&
            DeploymentPolicy.SafePath(recipe.Output, dot: true) &&
            recipe.Build is "static" or "npm" or "npm-vite" or "npm-angular",
            "Pages requires a repository-relative static output and a supported build recipe.");
        DeploymentPolicy.Require(recipe.Build == "static" || recipe.Output != ".", "A Node build must publish a dedicated output directory.");
        DeploymentPolicy.Require(recipe.NodeVersion is null or "20" or "22" or "24", "Choose a supported Node LTS major version.");
    }

    public static string Render(PagesRecipe recipe)
    {
        Validate(recipe);
        var install = recipe.Build == "static" ? "" : """
                  - uses: actions/setup-node@v4
                    with:
                      node-version: '__NODE_VERSION__'
                  - name: Build static output
                    working-directory: __DIRECTORY__
                    env:
                      BASE_PATH: ${{ steps.pages.outputs.base_path }}
                    run: |
                      npm ci
                      export PUBLIC_URL="$BASE_PATH/"
                      __BUILD__

            """.Replace("__DIRECTORY__", recipe.Directory, StringComparison.Ordinal)
                .Replace("__NODE_VERSION__", recipe.NodeVersion ?? "22", StringComparison.Ordinal)
                .Replace("__BUILD__", recipe.Build switch
                {
                    "npm-vite" => "npm run build -- --base \"$BASE_PATH/\"",
                    "npm-angular" => "npm run build -- --base-href \"$BASE_PATH/\"",
                    _ => "npm run build"
                }, StringComparison.Ordinal);
        return """
            name: Factory Central Pages
            run-name: Factory Pages ${{ inputs.deployment_id }}
            on:
              workflow_dispatch:
                inputs:
                  deployment_id:
                    required: true
                    type: string
            permissions: {}
            concurrency:
              group: factory-central-pages
              cancel-in-progress: false
            jobs:
              build:
                runs-on: ubuntu-latest
                permissions:
                  contents: read
                  pages: read
                steps:
                  - uses: actions/checkout@v4
                    with:
                      persist-credentials: false
                  - uses: actions/configure-pages@v5
                    id: pages
            __INSTALL__      - name: Stage site
                    env:
                      SOURCE: __OUTPUT__
                    run: |
                      real_source="$(realpath -- "$SOURCE")"
                      case "$real_source/" in "$GITHUB_WORKSPACE/"*) ;; *) exit 1 ;; esac
                      test -s "$SOURCE/index.html"
                      target="$(mktemp -d)"
                      rsync -a --no-links --exclude='.*' --exclude=node_modules \
                        --include='*/' --include='*.html' --include='*.css' --include='*.js' --include='*.mjs' \
                        --include='*.png' --include='*.jpg' --include='*.jpeg' --include='*.webp' --include='*.avif' --include='*.svg' \
                        --include='*.gif' --include='*.ico' --include='*.woff*' --include='*.ttf' --include='*.otf' \
                        --include='*.json' --include='*.webmanifest' --include='*.wasm' --include='*.bin' --include='*.data' \
                        --include='*.xml' --include='*.mp3' --include='*.ogg' --include='*.wav' --include='*.mp4' --exclude='*' \
                        "$SOURCE/" "$target/"
                      touch "$target/.nojekyll"
                      printf '%s\n' "$GITHUB_SHA" > "$target/factory-deployment-sha.txt"
                      echo "FACTORY_SITE=$target" >> "$GITHUB_ENV"
                  - uses: actions/upload-pages-artifact@v3
                    with:
                      path: ${{ env.FACTORY_SITE }}
              deploy:
                runs-on: ubuntu-latest
                needs: build
                permissions:
                  pages: write
                  id-token: write
                environment:
                  name: github-pages
                  url: ${{ steps.deployment.outputs.page_url }}
                steps:
                  - uses: actions/deploy-pages@v4
                    id: deployment
            """.Replace("__INSTALL__", install, StringComparison.Ordinal)
                .Replace("__OUTPUT__", $"'{recipe.Directory}/{recipe.Output}'", StringComparison.Ordinal) + "\n";
    }
}
