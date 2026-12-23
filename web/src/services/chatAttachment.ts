export const attachmentRoute = (topic:string,post:string,key:string) =>
  "/topics/"+topic+"/chat/"+encodeURIComponent(post)+"/attachments/"+encodeURIComponent(key);
