namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string Stacks = """
        const stacks = ts.stacks(projectId)
        const name = 'practice'
        const deployed = await stacks.deploy(name, {
          createOnly: true,
          spec: {
            name,
            regions: ['gru', 'fra'],
            services: [
              {
                name: 'web', image: webImage, port: 8080, readyPath: '/health/ready',
                environment: { API_URL: 'http://api:8080' }, dependsOn: ['api']
              },
              { name: 'api', image: apiImage }
            ]
          }
        })
        if (deployed.ok) console.log(deployed.data.status, deployed.data.version)
        else console.error(deployed.error.code, deployed.error.message)
        """;

    public const string StackHealth = """
        const current = await ts.stacks(projectId).get('practice')
        if (!current.ok) {
          console.error(current.error.code, current.error.message)
        } else {
          const stack = current.data
          if (stack.version !== expectedVersion) console.error('Deployment changed')
          else if (stack.error) console.error(stack.error)
          else if (stack.status === 'ready' && stack.activeVersion === expectedVersion) {
            console.log(stack.url)
          } else {
            for (const r of stack.regions) console.log(r.region, r.ready, '/', r.desired, r.status)
          }
        }
        """;

    public const string Apps = """
        const apps = ts.apps(projectId)
        const release = await apps.deploy('practice-club', {
          component,
          createOnly: true,
          placement: { regions: ['gru', 'fra'], primaryRegion: 'gru' }
        })
        if (!release.ok) {
          console.error(release.error.code, release.error.message)
        } else {
          const app = release.data
          const result = await apps.invoke(app.name, {
            path: '/api/goal', body: '7', expectedVersion: app.version
          })
          if (!result.ok) console.error(result.error.code, result.error.message)
          else if (result.data.status >= 200 && result.data.status < 300) {
            console.log(app.url, result.data.body)
          } else console.error('App returned', result.data.status)
        }
        """;
}
