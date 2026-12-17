using UnityEngine;

namespace Holosight.Vision
{
    // Physical stimulus only. Motion is never sent to CameraPoseTracker.
    public sealed class TrackingTable : MonoBehaviour
    {
        public Transform prop;
        public GameObject blocker;
        public CameraPoseTracker tracker;
        [SerializeField] Vector2 xy;
        [SerializeField] float roll,flip;
        Vector2 goalXY;
        float goalRoll,goalFlip;
        void OnEnable(){goalXY=xy;goalRoll=roll;goalFlip=flip;}
        void Update(){
            if(xy==goalXY && roll==goalRoll && flip==goalFlip)return;
            Apply(Vector2.MoveTowards(xy,goalXY,.24f*Time.deltaTime),
                Mathf.MoveTowards(roll,goalRoll,90f*Time.deltaTime),
                Mathf.MoveTowards(flip,goalFlip,100f*Time.deltaTime));
        }
        public void SetPhysicalPose(Vector2 location,float inPlaneAngle,float longAxisAngle)
        {
            goalXY=new Vector2(Mathf.Clamp(location.x,-.12f,.12f),Mathf.Clamp(location.y,-.085f,.085f));
            goalRoll=inPlaneAngle;goalFlip=longAxisAngle;
            Apply(goalXY,goalRoll,goalFlip);
        }
        void Apply(Vector2 location,float inPlaneAngle,float longAxisAngle)
        {
            xy=location;
            roll=inPlaneAngle;flip=longAxisAngle;
            var rotation=Quaternion.AngleAxis(roll,Vector3.forward)*Quaternion.Euler(0,flip,0);
            // Rest the rotating test prop just in front of the table. Dimensions are in display metres.
            float a=flip*Mathf.Deg2Rad;
            float lift=.055f*Mathf.Abs(Mathf.Sin(a)) + (Mathf.Cos(a)>=0?.026f:.047f)*Mathf.Abs(Mathf.Cos(a));
            prop.localPosition=new Vector3(xy.x,xy.y,-lift);
            prop.localRotation=rotation;
        }
        public void Translate(Vector3 worldDelta) {
            var d=prop.parent.InverseTransformVector(worldDelta);
            SetPhysicalPose(xy+new Vector2(d.x,d.y),roll,flip);
        }
        public void Act(string command)
        {
            switch(command){
                case "cmd-slide":goalXY=new Vector2(goalXY.x>.02f?-.078f:.086f,goalXY.y>0?-.02f:.028f);break;
                case "cmd-turn":goalRoll+=27;break;
                case "cmd-flip":goalFlip+=45;break;
                case "cmd-block":blocker.SetActive(!blocker.activeSelf);break;
                case "cmd-scan":tracker.DrawOverlay=!tracker.DrawOverlay;break;
                case "cmd-recalibrate":tracker.RequestRecalibration();break;
            }
        }
    }
}
