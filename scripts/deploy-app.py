"""Reference deployment helper. Student copies/adapts this to their own repository.
Receives service frontend|api and immutable IMAGE_NAME; creates or replaces that app's
configuration. This helper owns that configuration, so add custom env/settings here.
"""
import json, os, subprocess, sys, tempfile
from pathlib import Path

def main():
    service=sys.argv[1]
    if service not in ('frontend','api'):raise SystemExit('Choose frontend or api')
    e=os.environ
    required=['AZURE_SUBSCRIPTION_ID','RESOURCE_GROUP','CONTAINER_ENVIRONMENT','FRONTEND_APP','API_APP',
      'ACR_SERVER','RUNTIME_IDENTITY_ID','RUNTIME_CLIENT_ID','BLOB_SERVICE_URI','BLOB_CONTAINER','IMAGE_NAME']
    for key in required:
        if not e.get(key):raise SystemExit('Missing setting '+key)
    base=f'/subscriptions/{e["AZURE_SUBSCRIPTION_ID"]}/resourceGroups/{e["RESOURCE_GROUP"]}'
    name=e['FRONTEND_APP' if service=='frontend' else 'API_APP']
    identity=e['RUNTIME_IDENTITY_ID']
    env=[{'name':'ASPNETCORE_HTTP_PORTS','value':'8080'},
         {'name':'AZURE_CLIENT_ID','value':e['RUNTIME_CLIENT_ID']},
         {'name':'BlobServiceUri','value':e['BLOB_SERVICE_URI']},
         {'name':'BlobContainer','value':e['BLOB_CONTAINER']}]
    scale={'minReplicas':0,'maxReplicas':1}
    resources={'cpu':0.25,'memory':'0.5Gi'}
    if service=='api':
        # Passwordless: the app signs in to PostgreSQL with its managed identity.
        env+=[{'name':'Database__Host','value':'wp1-s07-pg-centralus.postgres.database.azure.com'},
              {'name':'Database__Name','value':'wp1_f26_s07'},
              {'name':'Database__Username','value':'id-wp1-f26-s07-runtime'},
              {'name':'Logging__LogLevel__Program','value':'Debug'}]  # for the Week 11 log excerpt
        # 5 replicas x MaxPoolSize 10 = 50 connections, under 80% of 100.
        scale={'minReplicas':0,'maxReplicas':1,
               'rules':[{'name':'http-concurrency-rule','http':{'metadata':{'concurrentRequests':'30'}}}]}
        resources={'cpu':0.25,'memory':'0.5Gi'}
    # Public API supports browser-based frontends; student must implement auth/CORS deliberately.
    doc={'location':'eastus2','identity':{'type':'UserAssigned','userAssignedIdentities':{identity:{}}},
      'properties':{'environmentId':base+'/providers/Microsoft.App/managedEnvironments/'+e['CONTAINER_ENVIRONMENT'],
        'workloadProfileName':'Consumption',
        'configuration':{'activeRevisionsMode':'Single','maxInactiveRevisions':10,'secrets':[],
          'registries':[{'server':e['ACR_SERVER'],'identity':identity}],
          'ingress':{'external':True,'targetPort':8080,'transport':'auto','allowInsecure':False}},
        'template':{'containers':[{'name':service,'image':e['IMAGE_NAME'],
          'resources':resources,'env':env}],
          'scale':scale}}}
    url='https://management.azure.com'+base+'/providers/Microsoft.App/containerApps/'+name+'?api-version=2025-07-01'
    with tempfile.TemporaryDirectory() as folder:
        path=Path(folder)/'app.json';path.write_text(json.dumps(doc));path.chmod(0o600)
        # Capture output so ARM's secret-bearing response never enters CI logs.
        result=subprocess.run(['az','rest','--method','PUT','--url',url,'--body','@'+str(path),
           '--only-show-errors','--output','none'],capture_output=True,text=True)
        if result.returncode:
            raise SystemExit(result.stderr)
    print('Deployment submitted for '+name+'; inspect revision readiness before declaring success.')

if __name__=='__main__':main()
